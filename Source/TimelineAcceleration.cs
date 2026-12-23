using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        // Per scan. One primary decoder and one independent verification decoder.
        private sealed partial class TimelineAcceleration
        {
            private readonly string probe = MediaTools.Find("ffprobe");
            private readonly bool cuda = File.Exists(Path.Combine(Environment.SystemDirectory, "nvcuda.dll"));
            private int failures;
            private string verifier;
            private const string Strict = "-xerror -err_detect explode ";
            private const string Nvidia = Strict + "-hwaccel cuda -hwaccel_output_format cuda ";
            private static readonly string AppDirectory = Path.GetDirectoryName(typeof(PartialMatcher).Assembly.Location);
            private static readonly string Validator = Path.Combine(AppDirectory, "FrameTwins.Validate2.exe");

            // A previous verification may finish during the next dispatch. Protect route state with gate.
            // Learn on separate clips, never decode a clip twice to time the routes.
            private readonly Dictionary<string, RouteTimes> timings = new Dictionary<string, RouteTimes>();
            private sealed class RouteTimes
            {
                private double single, dual; // seconds per billion source pixels
                private int sinceTrial, cooldown;
                private bool preferSingle, avoidSingle;

                internal RouteTimes(bool startSingle) { preferSingle = startSingle; }

                internal bool ChooseSingle(double work)
                {
                    if (cooldown > 0)
                    {
                        --cooldown;
                        return !avoidSingle;
                    }
                    // Prefer a modest job for a trial, but also adapt in scans
                    // consisting entirely of long, high-resolution videos.
                    if (single == 0 || dual == 0)
                    {
                        if ((single > 0 || dual > 0) && (work <= 16 || sinceTrial >= 3))
                            return single == 0;
                    }
                    else if (sinceTrial >= 16 && (work <= 16 || sinceTrial >= 24))
                        return !preferSingle;
                    return preferSingle;
                }

                internal void Rejected(bool usedSingle)
                {
                    // Includes preflight refusals. Only affects later files.
                    avoidSingle = usedSingle;
                    cooldown = 8;
                    sinceTrial = 0;
                }

                internal void Verified(bool usedSingle, double cost, bool waited)
                {
                    sinceTrial = usedSingle == preferSingle ? sinceTrial + 1 : 0;
                    if (waited) return;
                    double old = usedSingle ? single : dual;
                    double estimate = old == 0 ? cost : .75 * old + .25 * cost;
                    if (usedSingle) single = estimate; else dual = estimate;
                    // Require a clear lead before changing the preferred route.
                    if (single > 0 && dual > 0)
                    {
                        if (single < dual * .88) preferSingle = true;
                        if (dual < single * .88) preferSingle = false;
                    }
                }
            }

            private static bool Eligible(VideoItem v)
            {
                if (v.ExternalMediaDependencies || v.NeedsContentProof || v.MediaVersion == null || v.ToolVersion == null ||
                    (v.Codec != "h264" && v.Codec != "hevc") || v.Width < 128 || v.Height < 128 ||
                    v.Width > 3840 || v.Height > 3840 || (v.Width & 1) != 0 || (v.Height & 1) != 0 ||
                    !(v.FrameRate >= 15 && v.FrameRate <= 120.01) || !(v.Duration >= 12 && v.Duration <= 7200) ||
                    (double)v.Width * v.Height * v.Duration * v.FrameRate < 1800000000L) return false;
                string ext = Path.GetExtension(v.Path).ToLowerInvariant();
                return ext == ".mp4" || ext == ".mkv" || ext == ".mov" || ext == ".m4v";
            }

            // Never silently map 10-bit or full-range content to an 8-bit limited
            // format. Seek and display transformations stay on the software path.
            private string Transfer(VideoItem v, CancellationToken cancel, out bool progressive, out bool canSkip)
            {
                progressive = canSkip = false;
                string args = "-v error -protocol_whitelist file,pipe -select_streams v -show_entries " +
                    "stream=width,height,codec_name,pix_fmt,field_order,color_range,has_b_frames:" +
                    "stream_disposition=attached_pic:stream_side_data=side_data_type -of default -i \"" + v.Path + "\"";
                string info = Encoding.UTF8.GetString(Scanner.RunTool(probe, args, 4097, 10, cancel, true));
                if (info.Length == 0 || info.Length > 4096) return null;
                // The software validator needs exactly one video stream. A cover
                // image is safe for FFmpeg's V:0 mapping, but rules out that worker.
                Dictionary<string, string> fields = null;
                var streams = info.Trim().Split(new[] { "[STREAM]" }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var stream in streams)
                {
                    if (!stream.TrimEnd().EndsWith("[/STREAM]", StringComparison.Ordinal)) return null;
                    var track = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var line in stream.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (line == "[/STREAM]") continue;
                        int at = line.IndexOf('=');
                        if (at <= 0 || track.ContainsKey(line.Substring(0, at))) return null;
                        track.Add(line.Substring(0, at), line.Substring(at + 1));
                    }
                    string attached;
                    if (!track.TryGetValue("DISPOSITION:attached_pic", out attached)) return null;
                    if (attached == "1") continue;
                    if (attached != "0" || fields != null) return null;
                    fields = track;
                }
                string format, reorder;
                if (fields == null || !fields.TryGetValue("pix_fmt", out format) || fields.ContainsKey("side_data_type") ||
                    !fields.ContainsKey("codec_name") || fields["codec_name"] != v.Codec ||
                    !fields.ContainsKey("width") || fields["width"] != v.Width.ToString(CultureInfo.InvariantCulture) ||
                    !fields.ContainsKey("height") || fields["height"] != v.Height.ToString(CultureInfo.InvariantCulture) ||
                    !fields.ContainsKey("field_order") || (fields["field_order"] != "progressive" &&
                        !(fields["field_order"] == "unknown" && v.Codec == "hevc")) ||
                    !fields.ContainsKey("color_range") || (fields["color_range"] != "tv" && fields["color_range"] != "unknown"))
                    return null;
                progressive = fields["field_order"] == "progressive";
                int frames;
                canSkip = streams.Length == 1 && fields.TryGetValue("has_b_frames", out reorder) &&
                    Int32.TryParse(reorder, out frames) && frames > 0;
                if (format == "yuv420p") return "hwdownload,format=nv12,format=yuv420p,";
                if (format == "yuv420p10le" && v.Codec == "hevc") return "hwdownload,format=p010le,format=yuv420p10le,";
                return null;
            }

            // Also provides the primary hardware decoder on an AMD- or
            // Intel-only PC. Two APIs on one card never count as two devices.
            private string IndependentDevice(string decoder, CancellationToken cancel)
            {
                if (verifier != null) return verifier;
                foreach (string vendor in new[] { "0x1002", "0x8086" })
                {
                    string init = "-init_hw_device d3d11va=check:,vendor_id=" + vendor + " ";
                    try
                    {
                        Scanner.RunTool(decoder, "-nostdin -hide_banner -loglevel error " + init +
                            "-f lavfi -i color=size=16x16 -frames:v 1 -f null -", 1, 5, cancel, true);
                        return verifier = init + Strict + "-hwaccel d3d11va -hwaccel_device check -hwaccel_output_format d3d11 ";
                    }
                    catch (IOException) { cancel.ThrowIfCancellationRequested(); }
                }
                return verifier = "";
            }

            private static byte[] Hardware(VideoItem v, string decoder, int limit, string options,
                string transfer, CancellationToken cancel)
            {
                bool clean;
                byte[] bytes = DecodeFrames(v, decoder, limit, options, transfer, cancel, out clean);
                if (!clean || bytes.Length < 3 * Rate * FrameBytes ||
                    Math.Abs(v.Duration * Rate - bytes.Length / FrameBytes) >= 2) return null;
                return bytes;
            }

            private byte[] CrossCheck(Job job, VideoItem v, string decoder, int limit, string other,
                string transfer, CancellationToken cancel)
            {
                // Run both decoders together to share the filesystem cache. Cancel
                // and drain the second child even if the first launch fails.
                using (var pair = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    var second = Task.Factory.StartNew(() =>
                    {
                        try
                        {
                            // The next primary may overlap the previous verifier.
                            // Never launch two checks on the same physical device.
                            if (!verifierSlot.Wait(0, pair.Token))
                            {
                                job.WaitedForVerifier = true;
                                verifierSlot.Wait(pair.Token);
                            }
                            try
                            {
                                var bytes = Hardware(v, decoder, limit, other, transfer, pair.Token);
                                if (bytes == null) pair.Cancel();
                                return bytes;
                            }
                            finally { verifierSlot.Release(); }
                        }
                        catch (Exception ex)
                        {
                            pair.Cancel();
                            if (!(ex is OperationCanceledException) && !Recoverable(ex)) throw;
                            return null;
                        }
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    byte[] gpu, check;
                    try
                    {
                        gpu = Hardware(v, decoder, limit, Nvidia, transfer, pair.Token);
                        if (gpu == null) return null;
                        // Release only the primary device. All bytes stay local
                        // to this job until BOTH independent checks succeed.
                        PrimaryFinished(job);
                        check = second.GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        cancel.ThrowIfCancellationRequested();
                        return null;
                    }
                    finally
                    {
                        pair.Cancel();
                        second.GetAwaiter().GetResult();
                    }
                    cancel.ThrowIfCancellationRequested();
                    if (check == null || !gpu.SequenceEqual(check)) return null;
                    bool clean;
                    const int count = 4;
                    byte[] prefix = DecodeFrames(v, decoder, count, "", "", cancel, out clean);
                    return clean && prefix.Length == count * FrameBytes &&
                        prefix.SequenceEqual(gpu.Take(prefix.Length)) ? gpu : null;
                }
            }

            private static Process OpenValidator(string decoder, string path)
            {
                var assembly = typeof(PartialMatcher).Assembly;
                string app = AppDirectory, exe = Validator;
                if (!MetadataReader.CanUseHelper(app, decoder) || !File.Exists(exe)) return null;
                using (var expected = assembly.GetManifestResourceStream("FrameTwins.Validate.sha256"))
                using (var file = File.OpenRead(exe))
                using (var sha = SHA256.Create())
                {
                    if (expected == null || expected.Length != 32) return null;
                    var bytes = new byte[32];
                    if (expected.Read(bytes, 0, 32) != 32 || !bytes.SequenceEqual(sha.ComputeHash(file))) return null;
                    var start = new ProcessStartInfo(exe, "\"" + Path.GetDirectoryName(decoder) + "\" \"" + path + "\"") {
                        WorkingDirectory = app, CreateNoWindow = true, UseShellExecute = false,
                        RedirectStandardOutput = true, RedirectStandardError = true
                    };
                    return Process.Start(start);
                }
            }

            private static byte[] Evidence(Process process, int limit, CancellationTokenSource pair)
            {
                try
                {
                    using (var output = new MemoryStream())
                    {
                        var buffer = new byte[32768];
                        int n;
                        while ((n = process.StandardOutput.BaseStream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (output.Length + n > limit * FrameBytes) break;
                            output.Write(buffer, 0, n);
                        }
                        if (n == 0)
                        {
                            process.WaitForExit();
                            if (process.ExitCode == 0 && output.Length >= 3 * Rate * FrameBytes &&
                                output.Length % FrameBytes == 0) return output.ToArray();
                        }
                    }
                }
                catch (IOException) { }
                pair.Cancel();
                return null;
            }

            private static byte[] SingleDevice(VideoItem video, string decoder, int limit, string primary,
                string transfer, CancellationToken cancel, out bool attempted)
            {
                attempted = false;
                cancel.ThrowIfCancellationRequested();
                using (var child = OpenValidator(decoder, video.Path))
                {
                    if (child == null) return null;
                    using (var pair = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                    using (pair.Token.Register(() => Stop(child)))
                    {
                        Task<byte[]> cpu = null;
                        try
                        {
                            int diagnostic = 0;
                            child.ErrorDataReceived += (s, e) => { if (e.Data != null) Interlocked.Exchange(ref diagnostic, 1); };
                            child.BeginErrorReadLine();
                            pair.CancelAfter(TimeSpan.FromSeconds(10));
                            // No GPU startup for unsuitable frames, formats or drivers.
                            if (child.StandardOutput.BaseStream.ReadByte() != 'V') return null;
                            attempted = true;
                            // Evidence is emitted only at EOF. Allow software decode
                            // time here, independently of GPU progress monitoring.
                            pair.CancelAfter(TimeSpan.FromSeconds(DecodeBudget(video, false)));
                            cpu = Task.Factory.StartNew(() => Evidence(child, limit, pair),
                                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                            byte[] gpu = Hardware(video, decoder, limit, primary, transfer, pair.Token);
                            if (gpu == null) return null;
                            byte[] verified = cpu.GetAwaiter().GetResult();
                            if (pair.IsCancellationRequested || diagnostic != 0 || verified == null ||
                                !gpu.SequenceEqual(verified)) return null;
                            return gpu;
                        }
                        catch (OperationCanceledException) { cancel.ThrowIfCancellationRequested(); return null; }
                        finally
                        {
                            pair.Cancel();
                            if (cpu != null) cpu.GetAwaiter().GetResult();
                            child.WaitForExit();
                            cancel.ThrowIfCancellationRequested();
                        }
                    }
                }
            }

            internal byte[] TryDecode(Job job, VideoItem video, string decoder, string cache, CancellationToken cancel)
            {
                cancel.ThrowIfCancellationRequested();
                if (!job.Hardware || probe == null || !Eligible(video)) return null;
                try
                {
                    lock (gate) if (failures >= 3) return null;
                    Timeline reference = TryLegacyReference(video, decoder, cache, cancel);
                    string primary = cuda ? Nvidia : IndependentDevice(decoder, cancel);
                    if (String.IsNullOrEmpty(primary))
                    {
                        lock (gate) failures = 3;
                        return null;
                    }
                    bool progressive, canSkip;
                    string transfer = Transfer(video, cancel, out progressive, out canSkip);
                    if (transfer == null) return null;
                    int limit = (int)Math.Min(MaxFrames, Math.Ceiling(video.Duration * Rate) + 4);
                    job.RequireFullCpu = true;
                    byte[] data;
                    if (reference != null)
                    {
                        data = Hardware(video, decoder, limit, primary, transfer, cancel);
                        if (data != null)
                        {
                            byte[] baseline = Load(reference, ignored => { });
                            if (baseline == null || !baseline.SequenceEqual(data)) data = null;
                        }
                    }
                    else
                    {
                        // Unknown field order always requires complete CPU evidence.
                        string other = cuda && progressive ? IndependentDevice(decoder, cancel) : null;
                        bool single = String.IsNullOrEmpty(other);
                        RouteTimes choices = null;
                        double pixels = (double)video.Width * video.Height;
                        double work = pixels * video.FrameRate * video.Duration / 1e9;
                        if (!single && canSkip && MetadataReader.CanUseHelper(AppDirectory, decoder) && File.Exists(Validator))
                        {
                            bool small = pixels <= 2560 * 1080;
                            string key = video.Codec + transfer + (small ? "HD" : "UHD");
                            lock (gate)
                            {
                                if (!timings.TryGetValue(key, out choices))
                                    timings.Add(key, choices = new RouteTimes(small));
                                single = choices.ChooseSingle(work);
                            }
                        }
                        // Commit to one verifier before launching. A failed check
                        // returns to ReadTimeline for a fresh, full CPU decode.
                        var timer = Stopwatch.StartNew();
                        data = null;
                        try
                        {
                            if (single)
                            {
                                bool attempted;
                                data = SingleDevice(video, decoder, limit, primary, transfer, cancel, out attempted);
                                if (!attempted) { job.RequireFullCpu = false; return null; }
                            }
                            else data = CrossCheck(job, video, decoder, limit, other, transfer, cancel);
                            cancel.ThrowIfCancellationRequested();
                            // A preceding file may still own the other device.
                            // Do not train the route estimator on that queue delay.
                            if (data != null && choices != null)
                                lock (gate) choices.Verified(single, timer.Elapsed.TotalSeconds / work, job.WaitedForVerifier);
                        }
                        finally
                        {
                            if (data == null && choices != null && !cancel.IsCancellationRequested)
                                lock (gate) choices.Rejected(single);
                        }
                    }
                    cancel.ThrowIfCancellationRequested();
                    lock (gate) if (failures < 3) failures = data == null ? failures + 1 : 0;
                    return data;
                }
                catch (Exception ex)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (!Recoverable(ex) && !(ex is InvalidDataException) && !(ex is CryptographicException) &&
                        !(ex is InvalidOperationException)) throw;
                    lock (gate) ++failures;
                    return null;
                }
            }
        }
    }
}
