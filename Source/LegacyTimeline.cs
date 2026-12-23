using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        // An independently verified migration can authorize one previous tool key.
        // An ordinary install has no such binding. Never search by similar samples.
        private static bool IsToolKey(string value)
        {
            return value != null && value.Length == 64 &&
                value.All(c => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F'));
        }

        private static byte[] LegacyEntropy(string currentKey, string decoder)
        {
            // The current key already covers the probe, native helpers and DLLs.
            // Bind this one-time authorization to the actual decoder as well.
            using (var file = File.OpenRead(decoder))
            {
                string stamp = MediaVersions.StreamVersion(file);
                if (stamp == null) throw new InvalidDataException();
                return Encoding.UTF8.GetBytes("FrameTwins/LegacyTimeline/1\n" + currentKey + "\n" +
                    Path.GetFullPath(decoder).ToUpperInvariant() + "\n" + stamp);
            }
        }

        internal static byte[] CreateLegacyBinding(string oldKey, string currentKey)
        {
            if (!IsToolKey(oldKey) || !IsToolKey(currentKey) || oldKey == currentKey)
                throw new ArgumentException("Two distinct verified tool keys are required.");
            return ProtectedData.Protect(Encoding.ASCII.GetBytes(oldKey),
                LegacyEntropy(currentKey, MediaTools.Find("ffmpeg")), DataProtectionScope.CurrentUser);
        }

        // DPAPI can take several milliseconds per call. Recheck the complete
        // binding and the decoder identity, but decrypt identical bytes once.
        private static readonly object LegacyLock = new object();
        private static byte[] verifiedBinding, verifiedEntropy;
        private static string verifiedOldKey;

        private static string LegacyToolKey(string root, string currentKey, string decoder)
        {
            string path = Path.Combine(root, "DecodeTools-v1", "legacy-timeline-v1.bin");
            if (!File.Exists(path)) return null;
            using (var input = new BinaryReader(File.OpenRead(path)))
            {
                long size = input.BaseStream.Length;
                if (size < 64 || size > 4096) return null;
                byte[] binding = input.ReadBytes((int)size);
                byte[] entropy = LegacyEntropy(currentKey, decoder);
                lock (LegacyLock)
                {
                    if (verifiedOldKey != null && verifiedBinding.SequenceEqual(binding) &&
                        verifiedEntropy.SequenceEqual(entropy)) return verifiedOldKey;
                    string key = Encoding.ASCII.GetString(ProtectedData.Unprotect(binding, entropy,
                        DataProtectionScope.CurrentUser));
                    if (!IsToolKey(key) || key == currentKey) return null;
                    verifiedBinding = binding;
                    verifiedEntropy = entropy;
                    verifiedOldKey = key;
                    return key;
                }
            }
        }

        // The migration is restricted to the precise 1.52 fingerprint layout. Both
        // files need their own key-bound checksum, all metadata and five RGB frames.
        private static byte[] LegacySignature(string folder, string key, VideoItem video)
        {
            const int header = 46, rgb = 5 * 16 * 12 * 3, checksum = 32;
            string path = Path.Combine(folder, key + ".sig");
            using (var input = new BinaryReader(File.OpenRead(path)))
            {
                byte[] codec = Encoding.UTF8.GetBytes(video.Codec);
                int length = header + codec.Length + rgb;
                if (input.BaseStream.Length != length + checksum ||
                    input.ReadInt32() != 0x33464456 || input.ReadDouble() != video.Duration ||
                    input.ReadDouble() != video.FrameRate || input.ReadInt32() != video.Width ||
                    input.ReadInt32() != video.Height || input.ReadInt64() != video.BitRate ||
                    input.ReadInt64() != video.VideoBitRate || input.ReadUInt16() != codec.Length ||
                    !input.ReadBytes(codec.Length).SequenceEqual(codec)) return null;
                input.BaseStream.Position = 0;
                byte[] payload = input.ReadBytes(length);
                if (payload.Length != length) return null;
                using (var sha = SHA256.Create())
                {
                    byte[] prefix = Encoding.ASCII.GetBytes(key);
                    sha.TransformBlock(prefix, 0, prefix.Length, prefix, 0);
                    sha.TransformFinalBlock(payload, 0, length);
                    return sha.Hash.SequenceEqual(input.ReadBytes(checksum)) ? payload : null;
                }
            }
        }

        private static Timeline TryLegacyTimeline(VideoItem video, string decoder, string cache, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if ((long)video.Width * video.Height > 1920L * 1080 ||
                video.Width > 3840 || video.Height > 3840) return null;
            return TryLegacyReference(video, decoder, cache, cancel);
        }

        // Higher resolutions may serve only as a reference for an independent
        // full-timeline byte comparison. Only TryLegacyTimeline permits direct reuse.
        private static Timeline TryLegacyReference(VideoItem video, string decoder, string cache, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if (String.IsNullOrEmpty(cache) || String.IsNullOrEmpty(decoder) || String.IsNullOrEmpty(video.Path) ||
                video.ExternalMediaDependencies || video.NeedsContentProof || String.IsNullOrEmpty(video.MediaVersion) ||
                !IsToolKey(video.ToolVersion) || (video.Codec != "h264" && video.Codec != "hevc") ||
                video.Width <= 0 || video.Height <= 0 || video.BitRate < 0 || video.VideoBitRate < 0 ||
                !(video.FrameRate > 0) || Double.IsInfinity(video.FrameRate) ||
                !(video.Duration >= 3 && video.Duration * Rate <= MaxFrames)) return null;
            try
            {
                string ext = Path.GetExtension(video.Path).ToLowerInvariant();
                if (ext != ".mp4" && ext != ".mkv" && ext != ".mov" && ext != ".m4v") return null;
                string root = DataPaths.Folder;
                if (String.IsNullOrEmpty(root) || !String.Equals(Path.Combine(root, "Timelines-v2"),
                    Path.GetFullPath(cache), StringComparison.OrdinalIgnoreCase)) return null;
                string oldTool = LegacyToolKey(root, video.ToolVersion, decoder);
                if (oldTool == null) return null;
                cancel.ThrowIfCancellationRequested();
                string current = MediaVersions.FeatureKey(video);
                string previous = MediaVersions.FeatureKey(new VideoItem {
                    Path = video.Path, MediaVersion = video.MediaVersion, ToolVersion = oldTool
                });
                if (previous == null || current == null || previous == current ||
                    File.Exists(Path.Combine(cache, previous + ".short.timeline"))) return null;
                string path = Path.Combine(cache, previous + ".timeline");
                int frames;
                string version = TimelineProof.Verify(path, FrameBytes, MaxFrames, out frames);
                if (version == null || frames < Rate * 3 || Math.Abs(video.Duration * Rate - frames) >= 2)
                    return null;
                string folder = Path.Combine(root, "Fingerprints-v1");
                byte[] fresh = LegacySignature(folder, current, video);
                if (fresh == null) return null;
                byte[] old = LegacySignature(folder, previous, video);
                if (old == null || !fresh.SequenceEqual(old)) return null;
                cancel.ThrowIfCancellationRequested();
                if (MediaVersions.Current(video) != video.MediaVersion) return null;
                return new Timeline { Video = video, File = path, Frames = frames, RawVersion = version };
            }
            catch (Exception ex)
            {
                if (!Recoverable(ex) && !(ex is InvalidDataException) && !(ex is ArgumentException) &&
                    !(ex is CryptographicException)) throw;
                return null;
            }
        }
    }
}
