using System;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace FrameTwins
{
    internal static partial class SceneVariantMatcher
    {
        // Version the derived features independently of the 4 Hz RGB timeline.
        private const int DescriptorVersion = 0x31464353, DescriptorBytes = 38, DigestBytes = 32;

        private static bool CacheError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException ||
                ex is NotSupportedException || ex is CryptographicException;
        }

        private static Frame[] ReadDescriptors(Source source, string version, CancellationToken cancel)
        {
            if (!File.Exists(source.DescriptorPath)) return null;
            try
            {
                byte[] data;
                int payloadSize = source.Count * DescriptorBytes;
                using (var stream = new FileStream(source.DescriptorPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, 65536, FileOptions.SequentialScan))
                using (var reader = new BinaryReader(stream))
                {
                    if (stream.Length != 8L + version.Length + DigestBytes + payloadSize ||
                        reader.ReadInt32() != DescriptorVersion || reader.ReadInt32() != source.Count ||
                        Encoding.ASCII.GetString(reader.ReadBytes(version.Length)) != version) return null;
                    byte[] expected = reader.ReadBytes(DigestBytes);
                    data = reader.ReadBytes(payloadSize);
                    if (data.Length != payloadSize) return null;
                    using (var sha = SHA256.Create())
                        if (!expected.SequenceEqual(sha.ComputeHash(data))) return null;
                }

                var frames = new Frame[source.Count];
                var motion = new MotionSamples(source.Count);
                using (var reader = new BinaryReader(new MemoryStream(data, false)))
                    for (int i = 0; i < frames.Length; i++)
                    {
                        if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                        frames[i] = new Frame {
                            Fast = reader.ReadUInt64(), Slow = reader.ReadUInt64(), X = reader.ReadUInt64(), Y = reader.ReadUInt64(),
                            FastCount = reader.ReadByte(), SlowCount = reader.ReadByte(), Edges = reader.ReadByte(),
                            Red = reader.ReadByte(), Green = reader.ReadByte(), Blue = reader.ReadByte()
                        };
                        if (i >= Rate && frames[i].Active) motion.Words[i >> 6] |= 1UL << (i & 63);
                    }
                source.SetMotion(motion);
                return frames;
            }
            catch (Exception ex) { if (!CacheError(ex)) throw; return null; }
        }

        private static void SaveDescriptors(string path, string version, Frame[] frames, CancellationToken cancel)
        {
            byte[] data = new byte[frames.Length * DescriptorBytes];
            using (var writer = new BinaryWriter(new MemoryStream(data, true)))
                for (int i = 0; i < frames.Length; i++)
                {
                    if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                    Frame f = frames[i];
                    writer.Write(f.Fast); writer.Write(f.Slow); writer.Write(f.X); writer.Write(f.Y);
                    writer.Write(f.FastCount); writer.Write(f.SlowCount); writer.Write(f.Edges);
                    writer.Write(f.Red); writer.Write(f.Green); writer.Write(f.Blue);
                }
            PublishDescriptors(path, version, data, 0, frames.Length, cancel, true);
        }

        private static void PublishDescriptors(string path, string version, byte[] data, int offset, int count,
            CancellationToken cancel, bool replaceStale = false)
        {
            int length = count * DescriptorBytes;
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var output = new BinaryWriter(file))
                using (var sha = SHA256.Create())
                {
                    output.Write(DescriptorVersion); output.Write(count);
                    output.Write(Encoding.ASCII.GetBytes(version));
                    output.Write(sha.ComputeHash(data, offset, length));
                    output.Write(data, offset, length);
                }
                cancel.ThrowIfCancellationRequested();
                // A background batch must not replace a record published by
                // another scan. Only the regular reader repairs stale entries.
                if (replaceStale && File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch (Exception ex) { if (!CacheError(ex)) throw; }
            finally
            {
                try { File.Delete(temp); }
                catch (Exception ex) { if (!CacheError(ex)) throw; }
            }
        }
    }
}
