using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        // Each query video is read by just one worker at a time. Complete batches
        // are joined before the next one begins. No memo survives the comparison.
        private sealed class QueryMemo
        {
            internal DarkFrame[] Shapes;
            internal uint[] Keys;
            internal byte[] Pixels;
            private bool keepPixels;

            [StructLayout(LayoutKind.Sequential)]
            private struct MemoryStatus
            {
                public uint Size, Load;
                public long TotalPhysical, FreePhysical, TotalCommit, FreeCommit;
                public long TotalVirtual, FreeVirtual, FreeExtended;
            }

            [DllImport("kernel32.dll")]
            private static extern bool GlobalMemoryStatusEx(ref MemoryStatus info);

            internal static long Budget()
            {
                var info = new MemoryStatus { Size = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
                if (!GlobalMemoryStatusEx(ref info)) return 0;
                long free = Math.Min(info.FreePhysical, info.FreeCommit);
                // Leave at least 1 GiB of headroom. Never reserve more than a
                // quarter of the excess or one sixteenth of installed memory.
                return Math.Min(768L << 20, Math.Min(info.TotalPhysical / 16, (free - (1L << 30)) / 4));
            }

            internal static bool HasRoom() { return Budget() > 0; }

            internal static long Plan(List<Timeline> lines, int first, CancellationToken cancel)
            {
                if (first >= lines.Count - 1) return 0;
                long budget = Budget(), left = budget;
                if (budget <= 0) return 0;
                // Later inputs are queried the most. First reserve the expensive
                // derived data, leaving at least a third for repeated raw reads.
                for (int i = lines.Count - 1; i >= first; i--)
                {
                    cancel.ThrowIfCancellationRequested();
                    var line = lines[i];
                    if (line.RawVersion == null || line.File == null) continue;
                    long size = 256L + (72L + 4L * Bands.Length) * line.Frames;
                    if (size > left - budget / 3) continue;
                    left -= size;
                    line.Memo = new QueryMemo();
                }
                for (int i = lines.Count - 1; i >= first; i--)
                {
                    cancel.ThrowIfCancellationRequested();
                    var line = lines[i];
                    long size = 64L + (long)FrameBytes * line.Frames;
                    if (line.Memo == null || size > left) continue;
                    left -= size;
                    line.Memo.keepPixels = true;
                }
                return budget - left;
            }

            internal void Remember(byte[] bytes, DarkFrame[] shapes, CancellationToken cancel)
            {
                Shapes = shapes;
                if (keepPixels) Pixels = bytes;
                // No color key has its high bit set. Keep each band's original
                // position and mark unanchored frames without changing traversal.
                var keys = new uint[shapes.Length * Bands.Length];
                for (int frame = 0; frame < shapes.Length; frame++)
                {
                    if ((frame & 127) == 0) cancel.ThrowIfCancellationRequested();
                    int offset = frame * Bands.Length;
                    if (!Anchor(bytes, shapes, frame, shapes.Length)) keys[offset] = UInt32.MaxValue;
                    else for (int b = 0; b < Bands.Length; b++)
                        keys[offset + b] = Key(bytes, frame * FrameBytes, b);
                }
                Keys = keys;
            }
        }
    }
}
