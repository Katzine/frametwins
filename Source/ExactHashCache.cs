using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Duplicate
{
    // Only a full SHA-256 calculated from an open file with a verified source version enters this ledger.
    internal sealed class ExactHashCache
    {
        private const int Limit = 65536;
        private const int Magic = 0x31484456;
        private const int RecordBytes = 64;
        private readonly string path;
        private readonly Dictionary<string, string> previous = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> additions = new Dictionary<string, string>(StringComparer.Ordinal);

        internal ExactHashCache()
        {
            try
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (String.IsNullOrEmpty(local)) return;
                string folder = Path.Combine(local, "Duplicate Video Finder");
                Directory.CreateDirectory(folder);
                path = Path.Combine(folder, "ExactHashes-v1.bin");
                foreach (var pair in Read()) previous[pair.Key] = pair.Value;
            }
            catch (Exception ex) { if (!CacheError(ex)) throw; }
        }

        internal string Get(string key)
        {
            string digest;
            return key != null && previous.TryGetValue(key, out digest) ? digest : null;
        }

        internal void Add(string key, string digest)
        {
            if (path == null || key == null) return;
            lock (additions)
                if (additions.Count < Limit) additions[key] = digest;
        }

        internal void Commit()
        {
            if (path == null || additions.Count == 0) return;
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                // Readers only see complete snapshots. Reload under the writer lock to preserve other scans' additions.
                using (File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    var older = Read().Where(x => !additions.ContainsKey(x.Key)).ToList();
                    int skip = Math.Max(0, older.Count + additions.Count - Limit);
                    using (var body = new MemoryStream())
                    using (var output = new BinaryWriter(body, Encoding.UTF8, true))
                    {
                        output.Write(Magic);
                        output.Write(older.Count - skip + additions.Count);
                        foreach (var pair in older.Skip(skip).Concat(additions))
                        {
                            output.Write(FromHex(pair.Key));
                            output.Write(FromHex(pair.Value));
                        }
                        output.Flush();
                        byte[] bytes = body.GetBuffer();
                        int length = (int)body.Length;
                        using (var staged = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        using (var sha = SHA256.Create())
                        {
                            staged.Write(bytes, 0, length);
                            staged.Write(sha.ComputeHash(bytes, 0, length), 0, 32);
                        }
                    }
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else File.Move(temp, path);
                }
            }
            catch (Exception ex) { if (!CacheError(ex)) throw; }
            finally
            {
                try { File.Delete(temp); }
                catch (Exception ex) { if (!CacheError(ex)) throw; }
            }
        }

        private List<KeyValuePair<string, string>> Read()
        {
            var result = new List<KeyValuePair<string, string>>();
            if (!File.Exists(path)) return result;
            using (var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var reader = new BinaryReader(input))
            {
                long length = input.Length;
                if (length < 40 || length > 40L + Limit * RecordBytes || (length - 40) % RecordBytes != 0) return result;
                byte[] body = reader.ReadBytes((int)length - 32);
                if (body.Length != length - 32 || BitConverter.ToInt32(body, 0) != Magic ||
                    BitConverter.ToInt32(body, 4) != (length - 40) / RecordBytes) return result;
                using (var sha = SHA256.Create())
                    if (!sha.ComputeHash(body).SequenceEqual(reader.ReadBytes(32))) return result;
                for (int offset = 8; offset < body.Length; offset += RecordBytes)
                    result.Add(new KeyValuePair<string, string>(Hex(body, offset), Hex(body, offset + 32)));
            }
            return result;
        }

        private static string Hex(byte[] bytes, int offset)
        {
            return BitConverter.ToString(bytes, offset, 32).Replace("-", "");
        }

        private static byte[] FromHex(string value)
        {
            var bytes = new byte[32];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)((Nibble(value[2*i]) << 4) | Nibble(value[2*i+1]));
            return bytes;
        }

        private static int Nibble(char c) { return c <= '9' ? c - '0' : c - 'A' + 10; }

        private static bool CacheError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException ||
                ex is System.Security.SecurityException;
        }
    }
}
