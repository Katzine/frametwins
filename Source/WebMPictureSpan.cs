using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private sealed partial class ClipTimingChecks
        {
            // Both callers have read through a clean EOF and still hold both inputs.
            // The fallback changes only the duration test, never a picture or its placement.
            private double CheckPictureSpan(VideoItem clip, FrameReader reader, int count, int limit,
                double fps, CancellationToken cancel)
            {
                double end = reader.LastTime + 1 / fps;
                double startLimit = 1 / fps + .003, endLimit = 2 / fps + .003;
                double gap = clip.Duration - end;
                if (reader.FirstTime >= -.003 && reader.FirstTime <= startLimit && Math.Abs(gap) <= endLimit)
                    return end;

                bool roundedStart = reader.FirstTime > startLimit &&
                    reader.FirstTime <= Math.Round(startLimit * 1000) / 1000 && Math.Abs(gap) <= endLimit;
                bool audioTail = reader.FirstTime >= 0 && reader.FirstTime <= startLimit &&
                    gap > endLimit && gap <= .100;
                if ((roundedStart || audioTail) && count >= 6 && count < limit && reader.RegularWithinTwoMs &&
                    String.Equals(clip.Codec, "vp8", StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(Path.GetExtension(clip.Path), ".webm", StringComparison.OrdinalIgnoreCase) &&
                    ConfirmWebM(clip, count, fps, reader.FirstTime, reader.LastTime, audioTail, cancel))
                    return end;
                throw new IOException("The native picture timestamps did not cover the clip duration.");
            }

            // The transition and literal passes can ask for the same packet check.
            // Reuse only a success for the same held file version and decoder observations.
            private Tuple<VideoItem, int, double, double, double, bool> confirmedWebM;

            private bool ConfirmWebM(VideoItem clip, int count, double fps, double first, double last,
                bool audioTail, CancellationToken cancel)
            {
                cancel.ThrowIfCancellationRequested();
                var key = Tuple.Create(clip, count, fps, first, last, audioTail);
                if (key.Equals(confirmedWebM)) return true;
                string probe = MediaTools.Find("ffprobe");
                if (probe == null) return false;
                const int cap = 4 * 1024 * 1024;
                const string args = "-v error -protocol_whitelist file,pipe -show_entries " +
                    "format=format_name,start_time,duration:stream=index,codec_type,codec_name,avg_frame_rate,time_base,start_pts,duration_ts:" +
                    "packet=stream_index,pts,dts,duration,flags -of compact=nokey=1 ";
                byte[] report = Scanner.RunTool(probe, args + "\"" + clip.Path + "\"", cap + 1, 30, cancel, true);
                if (report.Length > cap) return false;
                using (var input = new StringReader(Encoding.ASCII.GetString(report)))
                    if (!CheckWebMPackets(input, clip.Duration, count, fps, first, last, audioTail, cancel)) return false;
                confirmedWebM = key;
                return true;
            }

            private static bool PositiveTick(string field, out int tick)
            {
                return Int32.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out tick) && tick > 0;
            }

            // Accept only two millisecond tracks with explicit packet timing. The compact
            // writer emits packets, then stream summaries, then the container summary.
            // Reject unknown fields, corrupt/discard flags, gaps and truncated reports.
            private static bool CheckWebMPackets(StringReader input, double duration, int count, double fps,
                double first, double last, bool audioTail, CancellationToken cancel)
            {
                int pictures = 0, audio = 0, videoStart = 0, videoLast = 0, origin = 0, audioLast = 0;
                long audioEnd = 0;
                string line;
                while ((line = input.ReadLine()) != null && line.StartsWith("packet|", StringComparison.Ordinal))
                {
                    if (((pictures + audio) & 511) == 0) cancel.ThrowIfCancellationRequested();
                    string[] row = line.Split('|');
                    int pts, length;
                    if (row.Length != 6 || row[2] != row[3] ||
                        !Int32.TryParse(row[2], NumberStyles.None, CultureInfo.InvariantCulture, out pts) ||
                        !PositiveTick(row[4], out length) || (row[5] != "K__" && row[5] != "___")) return false;
                    if (row[1] == "0")
                    {
                        if (pictures == 0)
                        {
                            if (row[5] != "K__") return false;
                            videoStart = pts;
                        }
                        if (pictures >= count || Math.Abs(pts - videoStart - pictures * 1000.0 / fps) > 1.01 ||
                            Math.Abs(length - 1000 / fps) > 1.01) return false;
                        videoLast = pts;
                        pictures++;
                    }
                    else if (row[1] == "1")
                    {
                        if (length > 1000) return false;
                        if (audio == 0) origin = pts;
                        else if (pts <= audioLast || Math.Abs(pts - audioEnd) > 1) return false;
                        audioLast = pts;
                        audioEnd = (long)pts + length;
                        audio++;
                    }
                    else return false;
                }
                if (pictures != count || audio < 2 || line == null ||
                    Math.Abs(videoStart - origin - first * 1000) > .01 ||
                    Math.Abs(videoLast - origin - last * 1000) > .01) return false;
                string[] video = line.Split('|');
                if (video.Length != 8 || video[0] != "stream" || video[1] != "0" || video[2] != "vp8" ||
                    video[3] != "video" || video[5] != "1/1000" ||
                    video[6] != videoStart.ToString(CultureInfo.InvariantCulture) || video[7] != "N/A") return false;
                string[] rate = video[4].Split('/');
                int numerator, denominator;
                if (rate.Length != 2 || !PositiveTick(rate[0], out numerator) || !PositiveTick(rate[1], out denominator) ||
                    Math.Abs(1000.0 * denominator / numerator - 1000 / fps) * count > 1) return false;
                if (input.ReadLine() != "stream|1|vorbis|audio|0/0|1/1000|" +
                    origin.ToString(CultureInfo.InvariantCulture) + "|N/A") return false;
                string[] format = (input.ReadLine() ?? "").Split('|');
                double startTime, total;
                if (format.Length != 4 || format[0] != "format" || format[1] != "matroska,webm" ||
                    !Double.TryParse(format[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out startTime) ||
                    !Double.TryParse(format[3], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out total) ||
                    !(Math.Abs(startTime * 1000 - origin) <= .01 && Math.Abs(total - duration) <= .000001) ||
                    input.ReadLine() != null) return false;
                // A trailing audio packet must actually extend past the video and
                // account for the reported end. Never infer a missing last picture.
                return !audioTail || (videoLast + 1000 / fps < audioLast &&
                    total * 1000 >= audioLast - 1 && total * 1000 <= audioEnd + 1);
            }
        }
    }
}
