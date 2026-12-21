using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private sealed partial class ClipTimingChecks
        {
            private sealed class RecoveryInput
            {
                internal bool Planar, Consistent = true;
                internal int ReversedCount;
                internal byte[] Stream;

                internal void Observe(int index, double time, double fps)
                {
                    if (ReversedCount == 0) return;
                    int tick = index;
                    if (index == ReversedCount - 2) tick++;
                    else if (index == ReversedCount - 1) tick--;
                    if (Math.Abs(time - tick / fps) > .001) Consistent = false;
                }
            }

            private sealed partial class FrameReader
            {
                private Task<bool> feed;
                private RecoveryInput retry;

                internal static FrameReader ForRetry(string decoder, VideoItem video, double seek, double fps,
                    int limit, CancellationTokenSource deadline, bool planar, int reversedCount, byte[] stream, bool fine = false)
                {
                    var input = new RecoveryInput { Planar = planar, Stream = stream, ReversedCount = reversedCount };
                    return new FrameReader(decoder, video.Path, seek, fps, limit, deadline,
                        planar ? "null" : fine ? null : "scale=320:180:flags=area", null, input) { retry = input };
                }

                // Only this private retry accepts a specific diagnostic after validating
                // every timestamp and the unmodified elementary stream's presentation order.
                internal bool ConfirmedTail(VideoItem clip, byte[] buffer, int count)
                {
                    try { Read(buffer); }
                    catch (FrameReadException ex)
                    {
                        return ex.IsTailOf(clip) && ex.ReversedTailCount == count && retry.Consistent &&
                            retry.ReversedCount == count && !deadline.IsCancellationRequested;
                    }
                    return false;
                }

                private void Feed(byte[] stream)
                {
                    var input = process.StandardInput.BaseStream;
                    feed = Task.Run(() =>
                    {
                        try
                        {
                            using (input) input.Write(stream, 0, stream.Length);
                            return true;
                        }
                        catch (IOException) { return false; }
                        catch (ObjectDisposedException) { return false; }
                    });
                }
            }
        }
    }
}
