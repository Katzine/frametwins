using System;
using System.Collections.Generic;
using System.Diagnostics;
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
            // Only called after the strict reader observed a reversal on the last
            // two decoded pictures. Never infer display order by sorting MP4 times.
            private bool ConfirmMp4Timing(VideoItem clip, int count, double fps, CancellationToken cancel)
            {
                cancel.ThrowIfCancellationRequested();
                if (count < 6 || count > 4096 || !(fps >= 4 && fps <= 120) ||
                    !String.Equals(Path.GetExtension(clip.Path), ".mp4", StringComparison.OrdinalIgnoreCase) ||
                    !String.Equals(clip.Codec, "h264", StringComparison.OrdinalIgnoreCase)) return false;
                string probe = MediaTools.Find("ffprobe");
                if (probe == null) return false;
                const string args = "-v error -protocol_whitelist file,pipe -select_streams v -show_entries " +
                    "format=format_name:stream=index,codec_type,codec_name,codec_tag_string,width,height,pix_fmt,field_order," +
                    "r_frame_rate,time_base,start_pts,duration_ts,nb_frames:packet=pts,dts,duration,flags,pos,size -of compact=nokey=1 ";
                const int cap = 1024 * 1024;
                byte[] bytes = Scanner.RunTool(probe, args + "\"" + clip.Path + "\"", cap + 1, 30, cancel, true);
                if (bytes.Length > cap) return false;
                var timing = new Mp4Timing(count);
                if (!timing.ReadTrack(Encoding.ASCII.GetString(bytes), clip, fps)) return false;

                // Compare the edited packet inventory above with the unedited
                // H.264 packets. Only a common preroll shift is allowed. trace_headers
                // reports syntax on stderr, so bound it separately from RunTool.
                string trace = "-hide_banner -nostdin -nostats -loglevel level+info -xerror -err_detect explode " +
                    "-protocol_whitelist file,pipe -ignore_editlist 1 -copyts -i \"" + clip.Path +
                    "\" -map 0:V:0 -bsf:v trace_headers -c:v copy -an -sn -dn -map_metadata -1 -f null -";
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                using (var child = Process.Start(new ProcessStartInfo(decoder, trace) {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true }))
                using (timeout.Token.Register(delegate { Stop(child); }))
                {
                    timeout.CancelAfter(30000);
                    try
                    {
                        var buffer = new byte[8192];
                        using (var output = new MemoryStream())
                        {
                            int n;
                            while ((n = child.StandardError.BaseStream.Read(buffer, 0, buffer.Length)) != 0)
                            {
                                if (output.Length + n > 16 * 1024 * 1024) return false;
                                output.Write(buffer, 0, n);
                            }
                            child.WaitForExit();
                            cancel.ThrowIfCancellationRequested();
                            if (child.ExitCode != 0 || timeout.IsCancellationRequested) return false;
                            output.Position = 0;
                            using (var lines = new StreamReader(output, Encoding.ASCII))
                                return timing.ReadHeaders(lines, cancel);
                        }
                    }
                    finally { if (!child.HasExited) { Stop(child); child.WaitForExit(2000); } }
                }
            }

            private sealed class Mp4Timing
            {
                private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
                private readonly int count;
                private readonly int[] pts, dts, sizes;
                private readonly bool[] key;
                private int step, rate;

                internal Mp4Timing(int count)
                {
                    this.count = count;
                    pts = new int[count]; dts = new int[count]; sizes = new int[count]; key = new bool[count];
                }

                internal bool ReadTrack(string report, VideoItem clip, double fps)
                {
                    using (var input = new StringReader(report))
                    {
                        long end = 0;
                        for (int i = 0; i < count; i++)
                        {
                            string[] row = (input.ReadLine() ?? "").Split('|');
                            int duration;
                            long pos;
                            if (row.Length != 7 || row[0] != "packet" ||
                                !Int32.TryParse(row[1], NumberStyles.None, Inv, out pts[i]) ||
                                !Int32.TryParse(row[2], NumberStyles.AllowLeadingSign, Inv, out dts[i]) ||
                                !PositiveTick(row[3], out duration) || !PositiveTick(row[4], out sizes[i]) ||
                                !Int64.TryParse(row[5], NumberStyles.None, Inv, out pos) ||
                                pos < end || pos > clip.Size - sizes[i] ||
                                (row[6] != "K__" && row[6] != "___")) return false;
                            end = pos + sizes[i];
                            key[i] = row[6] == "K__";
                            if (i == 0) step = duration;
                            if (duration != step || pts[i] < dts[i] ||
                                (i > 0 && Math.Abs((long)dts[i] - dts[i-1] - step) > 1)) return false;
                        }
                        string[] v = (input.ReadLine() ?? "").Split('|');
                        int durationTicks;
                        if (v.Length != 14 || v[0] != "stream" || v[1] != "0" || v[2] != "h264" ||
                            v[3] != "video" || v[4] != "avc1" || v[5] != clip.Width.ToString(Inv) ||
                            v[6] != clip.Height.ToString(Inv) || v[7] != "yuv420p" || v[8] != "progressive" ||
                            !v[9].EndsWith("/1", StringComparison.Ordinal) ||
                            !PositiveTick(v[9].Substring(0, v[9].Length - 2), out rate) ||
                            rate < 4 || rate > 120 || !(Math.Abs(fps - rate) * count / rate < .01) ||
                            step < 100 || step > 100000 || v[10] != "1/" + (rate * step).ToString(Inv) ||
                            v[11] != "0" || !PositiveTick(v[12], out durationTicks) || v[13] != count.ToString(Inv) ||
                            input.ReadLine() != "format|mov,mp4,m4a,3gp,3g2,mj2" || input.ReadLine() != null) return false;
                        if (!key[0] || pts[0] != 0 || dts[0] != -step ||
                            !(Math.Abs(clip.Duration - durationTicks / (double)(rate * step)) <= .000001)) return false;
                        int[] ordered = (int[])pts.Clone();
                        Array.Sort(ordered); // Validate the time grid only, never use this as picture order.
                        for (int i = 0; i < count; i++)
                        {
                            if (Math.Abs((long)ordered[i] - i * step) > step * .01 ||
                                Math.Abs((long)dts[i] - (i - 1) * step) > step * .01 ||
                                (i > 0 && Math.Abs((long)ordered[i] - ordered[i-1] - step) > 1)) return false;
                        }
                        if (durationTicks != ordered[count - 1] + step || !key[count - 3]) return false;
                        for (int i = count - 3; i < count; i++)
                            if (pts[i] != ordered[i] || pts[i] - dts[i] != step) return false;
                        return true;
                    }
                }

                // Only one progressive slice per packet, one SPS/PPS and type-0
                // counters within half the wrap range. Reject fields, reset commands,
                // changes of configuration, ambiguous order and incomplete endings.
                internal bool ReadHeaders(TextReader input, CancellationToken cancel)
                {
                    int index = -1, group = -1, halfRange = 0, nextFrame = 0, sps = 0, pps = 0;
                    bool terminal = false;
                    var fields = new Dictionary<string, int>();
                    var seen = new bool[count];
                    string line;
                    while ((line = input.ReadLine()) != null)
                    {
                        int prefix = line.IndexOf("[info] ", StringComparison.Ordinal);
                        if (prefix < 0) return false;
                        if (prefix != 0 && (line[0] != '[' || prefix != line.IndexOf("] ", StringComparison.Ordinal) + 2 ||
                            line.IndexOf(" @ ", 0, prefix, StringComparison.Ordinal) < 0)) return false;
                        if (!line.StartsWith("[trace_headers @ ", StringComparison.Ordinal)) continue;
                        string row = line.Substring(prefix + 7);
                        if (row.StartsWith("Packet: ", StringComparison.Ordinal))
                        {
                            cancel.ThrowIfCancellationRequested();
                            if (index == -1)
                            {
                                if (sps != 1 || pps != 1 || Value(fields,"frame_mbs_only_flag") != 1 ||
                                    Value(fields,"pic_order_cnt_type") != 0 || Value(fields,"fixed_frame_rate_flag") != 1 ||
                                    Value(fields,"num_units_in_tick") != 1 || Value(fields,"time_scale") != rate * 2 ||
                                    Value(fields,"bottom_field_pic_order_in_frame_present_flag") != 0 ||
                                    Value(fields,"num_slice_groups_minus1") != 0) return false;
                                int bits = Value(fields,"log2_max_pic_order_cnt_lsb_minus4");
                                if (bits < 0 || bits > 12) return false;
                                halfRange = 1 << (bits + 3);
                            }
                            else if (!Picture(fields, index, group, halfRange, seen, ref nextFrame)) return false;
                            fields.Clear();
                            if (++index >= count) return false;
                            if (key[index])
                            {
                                if (index > 0 && !seen[index - 1]) return false;
                                group = index; nextFrame = 0;
                            }
                            if (row != String.Format(Inv,"Packet: {0} bytes, {1}pts {2}, dts {3}, duration {4}.",
                                sizes[index], key[index] ? "key frame, " : "", pts[index] + step, dts[index] + step, step))
                                return false;
                            continue;
                        }
                        if (row.IndexOf(" = ", StringComparison.Ordinal) < 0) continue;
                        string[] parts = row.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        int value;
                        if (parts.Length != 5 || parts[3] != "=" ||
                            !Int32.TryParse(parts[4], NumberStyles.AllowLeadingSign, Inv, out value)) return false;
                        string name = parts[1];
                        if (name == "forbidden_zero_bit" || name == "seq_parameter_set_id" || name == "pic_parameter_set_id" ||
                            name == "adaptive_ref_pic_marking_mode_flag" || name == "no_output_of_prior_pics_flag" ||
                            name == "long_term_reference_flag" || name == "gaps_in_frame_num_allowed_flag")
                        { if (value != 0) return false; }
                        if (name == "nal_ref_idc" && index >= 0 && (value < 0 || value > 3 ||
                            (fields.ContainsKey(name) && (index != count-1 || value != 0 || fields[name] != 0)))) return false;
                        if (name == "field_pic_flag" || name == "memory_management_control_operation" ||
                            name == "delta_pic_order_cnt_bottom") return false;
                        if (name == "nal_unit_type")
                        {
                            if (index < 0)
                            {
                                if (value == 7) sps++; else if (value == 8) pps++; else return false;
                                continue;
                            }
                            if (value == 10 && index == count-1 && !terminal && fields.ContainsKey("pic_order_cnt_lsb"))
                            { terminal = true; continue; }
                            if (value != (key[index] ? 5 : 1)) return false;
                        }
                        if (terminal) return false;
                        if (fields.ContainsKey(name) && (name == "nal_unit_type" || name == "first_mb_in_slice" ||
                            name == "pic_parameter_set_id" || name == "pic_order_cnt_type" ||
                            name == "pic_order_cnt_lsb" || name == "slice_type" || name == "frame_num")) return false;
                        fields[name] = value;
                    }
                    return terminal && index == count-1 && group == count-3 &&
                        Picture(fields, index, group, halfRange, seen, ref nextFrame) && Array.TrueForAll(seen, b => b);
                }

                private static int Value(Dictionary<string, int> fields, string name)
                {
                    int value;
                    return fields.TryGetValue(name, out value) ? value : -1;
                }

                private bool Picture(Dictionary<string, int> fields, int i, int group, int halfRange, bool[] seen, ref int nextFrame)
                {
                    int type = Value(fields, "slice_type"), poc = Value(fields, "pic_order_cnt_lsb");
                    int reference = Value(fields, "nal_ref_idc");
                    if (Value(fields, "nal_unit_type") != (key[i] ? 5 : 1) || Value(fields, "first_mb_in_slice") != 0 ||
                        Value(fields, "frame_num") != nextFrame || Value(fields, "pic_parameter_set_id") != 0 ||
                        (type == 6 ? reference != 0 : reference <= 0) ||
                        (key[i] ? type != 7 || poc != 0 : type != 5 && type != 6) ||
                        poc < 0 || poc >= halfRange || (poc & 1) != 0) return false;
                    if (type != 6) nextFrame++;
                    int display = group + poc / 2;
                    if (display >= count || seen[display] || (display > group && key[display])) return false;
                    seen[display] = true;
                    if (i == count-2) return type == 5 && poc == 4;
                    if (i == count-1) return type == 6 && poc == 2;
                    return Math.Abs((long)pts[i] - display * step) <= step * .01;
                }
            }
        }
    }
}
