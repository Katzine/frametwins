using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private sealed partial class ClipTimingChecks
        {
            // Retry only complete decodes with the isolated final P/B timestamp fault.
            // Keep the original error on any missing evidence. No retiming, sorting or
            // skipping a clip picture, no cache publication by the failed reader.
            private TransitionResult RecoverMp4End(VideoItem source, VideoItem clip, int offset, int count,
                CancellationToken cancel)
            {
                const int streamCap = 64 * 1024 * 1024;
                double fps = NativeRate(clip.FrameRate);
                if (!ExcerptGroups.HasSourceDuration(source, clip) || clip.Duration < 3 || clip.Size > streamCap ||
                    count > 3600 || count < 6 || !(fps >= 4 && fps <= 120) || NativeRate(source.FrameRate) != fps ||
                    Math.Abs(count / fps - clip.Duration) > .001 || offset < 0 ||
                    clip.Width != source.Width || clip.Height != source.Height ||
                    clip.Width < 320 || clip.Height < 180 || clip.Width > 4096 || clip.Height > 2160 ||
                    (clip.Width & 7) != 0 || (clip.Height & 7) != 0 ||
                    !String.Equals(clip.Codec, "h264", StringComparison.OrdinalIgnoreCase) ||
                    !String.Equals(Path.GetExtension(clip.Path), ".mp4", StringComparison.OrdinalIgnoreCase)) return null;

                using (Hold(clip, cancel))
                using (Hold(source, cancel))
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    deadline.CancelAfter(IdleMilliseconds);
                    if (!ConfirmMp4Timing(clip, count, fps, cancel)) return null;
                    double shift = offset / (double)Rate;
                    int before = Math.Max(0, (int)Math.Floor((shift - .25) * fps));
                    double seek = Math.Max(0, before / fps - .0001);
                    int positions = (int)Math.Ceiling((shift + .25) * fps) - before + 1;
                    double first;
                    int position = LocateMp4End(source, clip, fps, count, seek, positions, deadline, out first);
                    if (position < 0) return null;
                    double start = seek + first + position / fps;
                    if (start < 0 || Math.Abs(start - shift) > .253 || start + clip.Duration > source.Duration) return null;

                    // Only a proven source hold immediately before the final picture
                    // can explain a one-frame discrepancy at higher resolution.
                    bool hold = false;
                    if (!CheckMp4Pictures(source, clip, fps, count, seek, position, first, deadline, null, ref hold))
                        return null;
                    byte[] stream = Scanner.RunTool(decoder,
                        "-nostdin -v error -xerror -err_detect explode -protocol_whitelist file,pipe -i \"" + clip.Path +
                        "\" -map 0:V:0 -an -sn -dn -c:v copy -bsf:v h264_mp4toannexb -f h264 pipe:1",
                        streamCap + 1, 30, cancel, true);
                    if (stream.Length == 0 || stream.Length > streamCap ||
                        !CheckMp4Pictures(source, clip, fps, count, seek, position, first, deadline, stream, ref hold))
                        return null;
                    cancel.ThrowIfCancellationRequested();
                    if (deadline.IsCancellationRequested) return null;
                    return new TransitionResult { Start = start, Length = clip.Duration, Covered = true };
                }
            }

            // Require one and only one literal, fixed-cadence placement under the
            // original picture thresholds, including the last picture.
            private int LocateMp4End(VideoItem source, VideoItem clip, double fps, int count, double seek,
                int positions, CancellationTokenSource deadline, out double first)
            {
                first = 0;
                using (var a = new FrameReader(decoder, source.Path, seek, fps, count + positions, deadline))
                using (var b = FrameReader.ForRetry(decoder, clip, 0, fps, count + 1, deadline, false, count, null, fine: true))
                {
                    var picture = new byte[PictureBytes];
                    var ring = new byte[positions][];
                    var excluded = new bool[positions];
                    for (int i = 0; i < positions; i++) ring[i] = new byte[PictureBytes];
                    for (int i = 0; i < positions - 1; i++) if (!a.Read(ring[i])) return -1;
                    for (int i = 0; i < count; i++)
                    {
                        if (!b.Read(picture) || !a.Read(ring[(i + positions - 1) % positions])) return -1;
                        bool any = false;
                        for (int j = 0; j < positions; j++)
                        {
                            if (excluded[j]) continue;
                            if (SamePicture(picture, ring[(i + j) % positions])) any = true;
                            else excluded[j] = true;
                        }
                        if (!any) return -1;
                    }
                    if (!b.ConfirmedTail(clip, picture, count)) return -1;
                    while (a.Read(picture)) { }
                    if (!a.RegularWithinTwoMs || Math.Abs(a.FirstTime) > 1 / fps + .003) return -1;
                    first = a.FirstTime;
                    int result = -1;
                    for (int j = 0; j < positions; j++) if (!excluded[j])
                    {
                        if (result >= 0) return -1;
                        result = j;
                    }
                    return result;
                }
            }

            private bool CheckMp4Pictures(VideoItem source, VideoItem clip, double fps, int count, double seek,
                int position, double first, CancellationTokenSource deadline, byte[] stream, ref bool hold)
            {
                bool native = stream != null;
                int size = native ? clip.Width * clip.Height * 3 / 2 : 320 * 180 * 3;
                using (var a = FrameReader.ForRetry(decoder, source, seek, fps, count + position + 2, deadline, native, 0, null))
                using (var b = FrameReader.ForRetry(decoder, clip, 0, fps, count + 1, deadline, native, count, null))
                using (var raw = !native ? null : FrameReader.ForRetry(decoder, clip, 0, fps, count + 1, deadline, true, 0, stream))
                {
                    var x = new byte[size];
                    var y = new byte[size];
                    var independent = native ? new byte[size] : null;
                    var previous = new byte[size];
                    var penultimate = native ? null : new byte[size];
                    for (int i = 0; i < position; i++) if (!a.Read(x)) return false;
                    for (int i = 0; i < count; i++)
                    {
                        if (!a.Read(x) || !b.Read(y)) return false;
                        // Read the original MP4 and the independently decoded elementary
                        // stream in lockstep. The two clip decodes must be byte-identical.
                        if (native && (!raw.Read(independent) || CompareBytes(independent, y, (UIntPtr)size) != 0))
                            return false;
                        if (i == count - 1)
                        {
                            if (!native)
                            {
                                if (CloseRgb(previous, y)) return false; // ambiguous last picture
                                hold = IsSourceRepeat(previous, x);
                                if (hold && (CloseRgb(x, y) || !CloseRgb(x, penultimate))) return false;
                            }
                            if (hold)
                            {
                                if (native && !ClosePlanes(previous, x, clip.Width, clip.Height)) return false;
                                if (!a.Read(x)) return false;
                            }
                            if (!native && CloseRgb(x, penultimate)) return false;
                        }
                        if (native ? !ClosePlanes(x, y, clip.Width, clip.Height) : !CloseRgb(x, y)) return false;
                        if (i == count - 2)
                        {
                            Buffer.BlockCopy(x, 0, previous, 0, size);
                            if (!native) Buffer.BlockCopy(y, 0, penultimate, 0, size);
                        }
                    }
                    if (!b.ConfirmedTail(clip, y, count)) return false;
                    if (native && (raw.Read(independent) || !raw.RegularWithinTwoMs || Math.Abs(raw.FirstTime) > .001))
                        return false;
                    while (a.Read(x)) { }
                    return a.RegularWithinTwoMs && Math.Abs(a.FirstTime - first) <= .000001;
                }
            }

            [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "memcmp")]
            private static extern int CompareBytes(byte[] a, byte[] b, UIntPtr size);

            private static bool IsSourceRepeat(byte[] a, byte[] b)
            {
                int total = 0, low = 255, high = 0;
                for (int i = 0; i < a.Length; i++)
                {
                    int delta = Math.Abs(a[i] - b[i]);
                    if (delta > 5) return false;
                    total += delta;
                    low = Math.Min(low, a[i]); high = Math.Max(high, a[i]);
                }
                return total * 4 <= a.Length && high - low > 30;
            }

            private static bool CloseRgb(byte[] a, byte[] b)
            {
                return CloseBlocks(a, b, 0, 320 * 3, 180, 12);
            }

            private static bool ClosePlanes(byte[] a, byte[] b, int width, int height)
            {
                int pixels = width * height;
                return CloseBlocks(a, b, 0, width, height, 4) &&
                    CloseBlocks(a, b, pixels, width / 2, height / 2, 4) &&
                    CloseBlocks(a, b, pixels + pixels / 4, width / 2, height / 2, 4);
            }

            // Apply the 4x4 local and overall budgets independently at each resolution.
            private static bool CloseBlocks(byte[] a, byte[] b, int start, int stride, int height, int block)
            {
                long total = 0;
                for (int y = 0; y < height; y += 4)
                    for (int x = 0; x < stride; x += block)
                    {
                        int tile = 0;
                        for (int r = 0; r < 4; r++)
                        {
                            int i = start + (y + r) * stride + x;
                            for (int end = i + block; i < end; i++)
                                tile += Math.Abs(a[i] - b[i]);
                        }
                        if (tile > 9 * block * 4) return false;
                        total += tile;
                    }
                return total <= 4L * stride * height;
            }
        }
    }
}
