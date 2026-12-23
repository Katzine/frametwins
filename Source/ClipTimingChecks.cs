using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private sealed partial class ClipTimingChecks
        {
            private const int FineWidth = 64, FineHeight = 40;
            internal const int PictureBytes = FineWidth * FineHeight * 3;
            private const int IdleMilliseconds = 90000;
            private readonly string decoder;
            private readonly bool reviewOnly;
            private readonly VerifiedFrameCache frames;
            private readonly VerificationWarnings warnings;
            private readonly Dictionary<Tuple<VideoItem, VideoItem, int>, Tuple<double, double>> checkedOffsets =
                new Dictionary<Tuple<VideoItem, VideoItem, int>, Tuple<double, double>>();

            internal ClipTimingChecks(string decoder) : this(decoder, null) { }

            internal ClipTimingChecks(string decoder, bool reviewOnly) : this(decoder, null, reviewOnly) { }

            internal ClipTimingChecks(string decoder, VerifiedFrameCache frames, bool reviewOnly = false)
            {
                this.decoder = decoder;
                this.frames = frames;
                warnings = frames == null ? new VerificationWarnings() : frames.Warnings;
                this.reviewOnly = reviewOnly;
            }

            internal bool Check(VideoItem source, VideoItem clip, int offset, CancellationToken cancel, Action<string> warn,
                out double start, out double seconds)
            {
                var key = Tuple.Create(source, clip, offset);
                Tuple<double, double> match;
                if (!checkedOffsets.TryGetValue(key, out match))
                {
                    try
                    {
                        string path = EvidencePath(source, clip, offset, true);
                        var cached = Recall(path, source, clip, cancel);
                        // The grade model is confined to post-match review. In particular,
                        // never let a cached review result nominate a scene or override
                        // a recorded discrepancy, transition, or decoder failure.
                        TransitionResult prior;
                        bool grade = reviewOnly && offset == 0 && transitions.TryGetValue(key, out prior) &&
                            prior == null && Math.Abs(source.Duration - clip.Duration) <= .003 &&
                            Math.Abs(source.FrameRate - clip.FrameRate) * clip.Duration < .1 &&
                            clip.Duration * clip.FrameRate >= GradeVerification.MinimumFrames;
                        if (grade && cached == null)
                        {
                            path = EvidencePath(source, clip, offset, true, true);
                            cached = Recall(path, source, clip, cancel);
                        }
                        if (cached != null && cached.Covered) match = Tuple.Create(cached.Start, cached.Length);
                        else
                        {
                            match = ReadAlignment(source, clip, offset / (double)Rate, cancel, grade);
                            if (match != null) Remember(path, new TransitionResult {
                                Start = match.Item1, Length = match.Item2, Covered = true }, cancel);
                        }
                    }
                    catch (Exception ex)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (!Recoverable(ex)) throw;
                        warnings.Report(source, clip, offset, ex, warn);
                        match = null;
                    }
                    checkedOffsets.Add(key, match);
                }
                start = match == null ? 0 : match.Item1;
                seconds = match == null ? 0 : match.Item2;
                if (match != null) RecordCoverage(source, clip);
                return match != null;
            }

            private Tuple<double, double> ReadAlignment(VideoItem source, VideoItem clip, double shift, CancellationToken cancel,
                bool checkGrade)
            {
                // Preserve exact nonstandard native rates (and the old metadata-drift tolerance)
                // for pairs the fixed-phase verifier already understood.
                bool sameReported = Math.Abs(source.FrameRate - clip.FrameRate) * clip.Duration < .1;
                double clipFps = sameReported ? clip.FrameRate : NativeRate(clip.FrameRate);
                double sourceFps = sameReported ? clipFps : NativeRate(source.FrameRate);
                if (!(sourceFps >= 4 && sourceFps <= 120 && clipFps >= 4 && clipFps <= 120) ||
                    !(clip.Duration > 0 && source.Duration >= clip.Duration && source.Duration * Rate <= MaxFrames &&
                      Math.Abs(shift) <= source.Duration)) return null;
                // An unknown demuxer or a playlist can depend on files that holding the
                // two named inputs cannot stabilize. The metadata stage clears ToolVersion.
                if (source.ExternalMediaDependencies || clip.ExternalMediaDependencies ||
                    source.ToolVersion == null || clip.ToolVersion == null) return null;
                int before = Math.Max(0, (int)Math.Floor((shift - .25) * sourceFps));
                int offsets = (int)Math.Ceiling((shift + .25) * sourceFps) - before + 1;
                if (offsets <= 0) return null;
                double seek = Math.Max(0, before / sourceFps - .0001);
                int clipLimit = (int)Math.Ceiling(clip.Duration * clipFps) + 4;
                int sourceLimit = (int)Math.Ceiling(clip.Duration * sourceFps) + offsets + 4;
                double ratio = sourceFps / clipFps;
                // At the same playback cadence a phase shift partway through is an edit.
                bool convertedRate = Math.Abs(sourceFps - clipFps) * clip.Duration >= .1;
                if (!convertedRate) ratio = 1;
                int numerator = 0, phases = 0;
                if (ratio < 1 && !RepeatRatio(ratio, clip.Duration * clipFps, out numerator, out phases)) return null;
                int minStep = Math.Max(1, (int)Math.Floor(ratio) - 1), maxStep = (int)Math.Ceiling(ratio) + 1;
                using (var clipFile = Hold(clip, cancel))
                using (var sourceFile = Hold(source, cancel))
                using (var pair = frames == null ? null : frames.OpenPair(decoder, clip, clipFps, clipLimit,
                    source, seek, sourceFps, sourceLimit, cancel))
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    deadline.CancelAfter(IdleMilliseconds);
                    using (var shorter = new FrameReader(decoder, clip, 0, clipFps, clipLimit, deadline, pair == null ? null : pair.TakeClip()))
                    using (var longer = new FrameReader(decoder, source, seek, sourceFps, sourceLimit, deadline, pair == null ? null : pair.TakeSource()))
                    {
                        var picture = new byte[PictureBytes];
                        var nearby = new NativePicture[offsets + 2];
                        for (int i = 0; i < nearby.Length; i++) nearby[i] = new NativePicture(PictureBytes);
                        var models = new CadenceMatch[NativePicture.ProfileCount];
                        for (int i = 0; i < models.Length; i++) models[i] = new CadenceMatch(i, offsets, phases);
                        var grade = checkGrade ? new GradeVerification() : null;
                        int next = 0, count = 0, previousFirst = -1;
                        while (shorter.Read(picture))
                        {
                            if (++count >= clipLimit) throw new IOException("More native pictures than expected.");
                            int index = count - 1, first = index, last = index, lowerPhases = 0;
                            if (phases > 0)
                            {
                                // With higher-rate encodes one GLOBAL phase must explain every
                                // repeat. Arbitrary per-picture holds would hide cadence edits.
                                long position = (long)index * numerator;
                                int remainder = (int)(position % phases);
                                first = (int)(position / phases);
                                last = remainder == 0 ? first : first + 1;
                                lowerPhases = (1 << (phases - remainder)) - 1;
                            }
                            else if (convertedRate && index > 0)
                            {
                                // A rate converter may select either neighboring source picture.
                                // All choices must stay within one original tick of the SAME phase.
                                first = (int)Math.Ceiling(index * ratio - 1.000001);
                                last = (int)Math.Floor(index * ratio + 1.000001);
                            }
                            while (next < last + offsets)
                            {
                                if (!longer.Read(nearby[next % nearby.Length].ForReading()))
                                {
                                    if (next + 2 < Math.Min(sourceLimit, (source.Duration - seek) * sourceFps))
                                        throw new IOException("The source picture sequence ended early.");
                                    break;
                                }
                                next++;
                            }
                            bool any = false;
                            foreach (var model in models)
                                if (model.Active) any |= model.Advance(picture, nearby, next, first, last, previousFirst, minStep, maxStep, lowerPhases);
                            // Reuse the decoded pictures, with no time search for the grade.
                            if (grade != null && (next <= index ||
                                !grade.Add(nearby[index % nearby.Length].Color(0), picture))) grade = null;
                            if (!any && grade == null) return null;
                            previousFirst = first;
                        }
                        if (count == 0) throw new IOException("The clip contains no complete native picture.");
                        // Clean termination and a PTS for every picture, including the final one.
                        while (longer.Read(picture)) { next++; }
                        cancel.ThrowIfCancellationRequested();
                        if (shorter.FirstIrregular != Int32.MaxValue) return null;
                        double lastTime = CheckPictureSpan(clip, shorter, count, clipLimit, clipFps, cancel);
                        double best = Double.NaN;
                        for (int i = 0; i < offsets; i++)
                        {
                            // Irregular timestamps in an unused lookahead after the matched
                            // interval (such as a shortened final source frame) do not affect it.
                            bool complete = false;
                            foreach (var model in models)
                                if (model.EndedBefore(i, previousFirst, longer.FirstIrregular)) { complete = true; break; }
                            if (!complete) continue;
                            double start = seek + longer.FirstTime + i / sourceFps - shorter.FirstTime;
                            if (start < -.003 || Math.Abs(start - shift) > .25 + .003) continue;
                            if (Double.IsNaN(best) || Math.Abs(start - shift) < Math.Abs(best - shift))
                                best = Math.Max(0, start);
                        }
                        if (Double.IsNaN(best))
                        {
                            if (grade == null || !grade.Complete(count, next, shorter, longer, clipFps,
                                source.Duration, clip.Duration)) return null;
                            return Tuple.Create(0.0, Math.Min(clip.Duration, source.Duration));
                        }
                        double seconds = Math.Min(Math.Min(lastTime, clip.Duration), source.Duration - best);
                        return clip.Duration - seconds <= ExcerptGroups.EdgeTolerance(clip) ? Tuple.Create(best, seconds) : null;
                    }
                }
            }

            private static readonly double[] StandardRates = {
                12, 15, 24000.0 / 1001, 24, 25, 30000.0 / 1001, 30, 48, 50, 60000.0 / 1001, 60, 120000.0 / 1001, 120
            };

            private static double NativeRate(double reported)
            {
                // Container average rates can include a partial final sample or an edit list.
                // The reader independently validates every presented timestamp against this rate.
                foreach (double standard in StandardRates)
                    if (Math.Abs(standard - reported) <= standard * .0004) return standard;
                return reported;
            }

            private static bool RepeatRatio(double ratio, double frames, out int numerator, out int denominator)
            {
                // Only compact rational repeat patterns. Every possible global phase is
                // retained exactly as a bit, so neither rounding nor a greedy choice can hide an edit.
                for (denominator = 2; denominator <= 12; denominator++)
                {
                    numerator = (int)Math.Round(ratio * denominator);
                    if (numerator > 0 && numerator < denominator &&
                        Math.Abs(ratio - numerator / (double)denominator) * frames <= .01) return true;
                }
                numerator = denominator = 0;
                return false;
            }

            private sealed class CadenceMatch
            {
                private readonly int profile, phases;
                private int lastLowerPhases;
                private readonly int[] paths;
                private readonly sbyte[] comparisons;
                internal bool Active = true;

                internal CadenceMatch(int profile, int offsets, int phases)
                {
                    this.profile = profile;
                    this.phases = phases;
                    paths = new int[offsets];
                    comparisons = new sbyte[offsets + 2];
                    for (int i = 0; i < offsets; i++) paths[i] = phases == 0 ? 1 : (1 << phases) - 1;
                }

                internal bool Advance(byte[] clip, NativePicture[] ring, int next, int first, int last,
                    int previousFirst, int minStep, int maxStep, int lowerPhases)
                {
                    lastLowerPhases = lowerPhases;
                    Array.Clear(comparisons, 0, comparisons.Length);
                    Active = false;
                    for (int offset = 0; offset < paths.Length; offset++)
                    {
                        int previous = paths[offset];
                        if (previous == 0) continue;
                        int surviving = 0;
                        for (int frame = first; frame <= last && frame + offset < next; frame++)
                        {
                            int candidate;
                            if (phases > 0)
                            {
                                candidate = previous & (frame == first ? lowerPhases : ~lowerPhases);
                                if (candidate == 0) continue;
                            }
                            else
                            {
                                if (previousFirst >= 0 && !CanFollow(previous, frame - previousFirst, minStep, maxStep)) continue;
                                candidate = 1 << (frame - first);
                            }
                            int slot = (offset + frame) % ring.Length;
                            if (comparisons[slot] == 0)
                                comparisons[slot] = (sbyte)(SamePicture(clip, ring[slot].Color(profile)) ? 1 : -1);
                            if (comparisons[slot] > 0) surviving |= candidate;
                        }
                        paths[offset] = surviving;
                        Active |= surviving != 0;
                    }
                    return Active;
                }

                private static bool CanFollow(int previous, int distance, int minStep, int maxStep)
                {
                    for (int bit = 0; previous != 0; bit++, previous >>= 1)
                        if ((previous & 1) != 0 && distance - bit >= minStep && distance - bit <= maxStep) return true;
                    return false;
                }

                internal bool EndedBefore(int offset, int first, int limit)
                {
                    int mask = paths[offset];
                    if (phases > 0)
                        mask = ((mask & lastLowerPhases) == 0 ? 0 : 1) | ((mask & ~lastLowerPhases) == 0 ? 0 : 2);
                    for (int frame = first + offset; mask != 0; mask >>= 1, frame++)
                        if ((mask & 1) != 0 && frame < limit) return true;
                    return false;
                }
            }

            private static FileStream Hold(VideoItem video, CancellationToken cancel)
            {
                var fallback = MediaVersions.HoldFallback(video, cancel);
                if (fallback != null) return fallback;
                var file = File.Open(video.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                try
                {
                    if (video.MediaVersion == null || video.MediaVersion != MediaVersions.Current(video, file))
                        throw new IOException("The file changed after its timeline was read.");
                    return file;
                }
                catch { file.Dispose(); throw; }
            }

            private static bool SamePicture(byte[] a, byte[] b)
            {
                if (MatchScores.Enabled && a.Length == PictureBytes && b.Length == PictureBytes)
                    return MatchScores.SamePicture(ref a[0], ref b[0]) != 0;
                // Check local tiles as well as global color error, so the surrounding
                // background cannot hide a small changed subject or an inserted graphic.
                int total = 0;
                for (int y = 0; y < FineHeight; y += 4)
                    for (int x = 0; x < FineWidth; x += 4)
                    {
                        int tile = 0;
                        for (int row = 0; row < 4; row++)
                        {
                            int p = ((y + row) * FineWidth + x) * 3;
                            for (int end = p + 12; p < end; p++) tile += Math.Abs(a[p] - b[p]);
                        }
                        if (tile > 9 * 4 * 4 * 3) return false;
                        total += tile;
                    }
                return total <= 4 * PictureBytes;
            }

            private sealed partial class FrameReader : IDisposable
            {
                private readonly Process process;
                private readonly string inputPath;
                private readonly int limit;
                private int firstReversal;
                private int orderDiagnostics;
                private bool otherDiagnostic;
                private readonly CancellationTokenSource deadline;
                private readonly CancellationTokenRegistration stop;
                private readonly Stream output;
                private readonly Stopwatch heartbeat = Stopwatch.StartNew();
                private VerifiedFrameCache.Sequence sequence;
                private int frames, timestamps;
                private bool diagnostic, finished, started;
                internal int FirstIrregular = Int32.MaxValue;
                internal double FirstTime, LastTime;
                internal bool RegularWithinTwoMs = true;

                // Only the standard native reader, inside both Hold scopes, may share data.
                // Edge and zoom checks use different filters and always run independently.
                internal FrameReader(string decoder, VideoItem video, double seek, double fps, int limit,
                    CancellationTokenSource deadline, VerifiedFrameCache cache)
                    : this(decoder, video.Path, seek, fps, limit, deadline, null,
                        cache == null ? null : cache.Open(decoder, video, seek, fps, limit)) { }

                internal FrameReader(string decoder, VideoItem video, double seek, double fps, int limit,
                    CancellationTokenSource deadline, VerifiedFrameCache.Sequence sequence)
                    : this(decoder, video.Path, seek, fps, limit, deadline, null, sequence) { }

                internal FrameReader(string decoder, string path, double seek, double fps, int limit,
                    CancellationTokenSource deadline, string filter = null, bool grayscale = false)
                    : this(decoder, path, seek, fps, limit, deadline, filter, null, null, grayscale) { }

                private FrameReader(string decoder, string path, double seek, double fps, int limit,
                    CancellationTokenSource deadline, string filter, VerifiedFrameCache.Sequence sequence,
                    RecoveryInput recovery = null, bool grayscale = false)
                {
                    this.deadline = deadline;
                    this.inputPath = path;
                    this.limit = limit;
                    this.sequence = sequence;
                    if (sequence != null && sequence.Count != 0)
                    {
                        FirstTime = sequence.FirstTime;
                        LastTime = sequence.LastTime;
                        FirstIrregular = sequence.FirstIrregular;
                        RegularWithinTwoMs = sequence.RegularWithinTwoMs;
                        return;
                    }
                    string args = "-nostdin -v error -xerror -err_detect explode -protocol_whitelist file,pipe -threads 2 " +
                        (seek > 0 ? "-ss " + seek.ToString("0.######", CultureInfo.InvariantCulture) + " " : "") +
                        (recovery != null && recovery.Stream != null ? "-f h264 -i pipe:0" : "-i \"" + path + "\"") +
                        " -map 0:V:0 -an -sn -dn -filter_threads 1 -vf " + (filter ?? "scale=64:40:flags=area") + " " +
                        "-fps_mode passthrough -enc_time_base 1:1000000 -frames:v " + limit.ToString(CultureInfo.InvariantCulture) +
                        " -stats_mux_pre pipe:2 -stats_mux_pre_fmt \"frame {pts}\" -threads 1 -pix_fmt " +
                        (grayscale ? "gray" : recovery != null && recovery.Planar ? "yuv420p" : "rgb24") + " -f rawvideo pipe:1";
                    process = new Process { StartInfo = new ProcessStartInfo(decoder, args) { UseShellExecute = false,
                        RedirectStandardInput = recovery != null && recovery.Stream != null,
                        CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
                    process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data == null) return;
                        long microseconds;
                        if (!e.Data.StartsWith("frame ", StringComparison.Ordinal) ||
                            !Int64.TryParse(e.Data.Substring(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out microseconds))
                        {
                            diagnostic = true;
                            if (e.Data.IndexOf("non monotonically increasing dts", StringComparison.OrdinalIgnoreCase) < 0)
                                otherDiagnostic = true;
                            else
                            {
                                orderDiagnostics++;
                                if (recovery != null && (!e.Data.StartsWith("[rawvideo @ ", StringComparison.Ordinal) ||
                                    e.Data.IndexOf("] Application provided invalid, non monotonically increasing dts to muxer in stream 0: ",
                                        StringComparison.Ordinal) < 0)) otherDiagnostic = true;
                            }
                            return;
                        }
                        double time = microseconds / 1000000.0;
                        if (recovery != null) recovery.Observe(timestamps, time, fps);
                        if (timestamps == 0) FirstTime = time;
                        else if (time < LastTime && firstReversal == 0) firstReversal = timestamps;
                        if (Math.Abs(time - FirstTime - timestamps / fps) > .002) RegularWithinTwoMs = false;
                        if (Math.Abs(time - FirstTime - timestamps / fps) > Math.Max(.002, .2 / fps) && timestamps < FirstIrregular)
                            FirstIrregular = timestamps;
                        timestamps++;
                        LastTime = time;
                    };
                    try
                    {
                        process.Start();
                        started = true;
                        stop = deadline.Token.Register(delegate { Stop(process); });
                        process.BeginErrorReadLine();
                        if (recovery != null && recovery.Stream != null) Feed(recovery.Stream);
                        output = process.StandardOutput.BaseStream;
                    }
                    catch { Dispose(); throw; }
                }

                internal bool Read(byte[] picture)
                {
                    if (finished) return false;
                    int size = 0;
                    if (process == null)
                    {
                        if (frames < sequence.Count)
                        {
                            sequence.CopyTo(frames, picture);
                            size = picture.Length;
                        }
                    }
                    else
                        while (size < picture.Length)
                        {
                            int bytes = output.Read(picture, size, picture.Length - size);
                            if (bytes == 0) break;
                            size += bytes;
                        }
                    if (deadline.IsCancellationRequested) throw new IOException("The frame timing check was interrupted.");
                    if (size == picture.Length)
                    {
                        if (process != null && sequence != null && !sequence.Append(frames, picture))
                            sequence = null;
                        frames++;
                        if (heartbeat.ElapsedMilliseconds >= 1000)
                        {
                            deadline.CancelAfter(IdleMilliseconds);
                            heartbeat.Restart();
                        }
                        return true;
                    }
                    if (process != null)
                    {
                        process.WaitForExit(); // Also waits for the asynchronous timestamp reader.
                        if (feed != null && !feed.GetAwaiter().GetResult())
                            throw new IOException("The independent video decode was interrupted.");
                        if (process.ExitCode != 0 || diagnostic || size != 0 || frames != timestamps)
                        {
                            // Describe an observed reversal only on an otherwise complete read.
                            // Never reorder, drop or cache frames from a failed decode.
                            if (diagnostic && !otherDiagnostic && firstReversal > 0 &&
                                process.ExitCode == 0 && size == 0 && frames == timestamps)
                            {
                                if (orderDiagnostics == 1 && frames < limit && firstReversal == frames - 1)
                                    throw new FrameReadException(inputPath, frames);
                                throw new FrameReadException(inputPath, "Video timestamps are out of order. Review the footage before deleting.");
                            }
                            throw new FrameReadException(inputPath, "FFmpeg could not provide a complete, error-free native picture sequence.");
                        }
                    }
                    finished = true;
                    return false;
                }

                public void Dispose()
                {
                    if (sequence != null)
                    {
                        // No draining on a mismatch. Only a validated EOF can publish pictures.
                        sequence.Release(finished && !deadline.IsCancellationRequested ? frames : 0,
                            FirstTime, LastTime, FirstIrregular, RegularWithinTwoMs);
                        sequence = null;
                    }
                    if (process == null) return;
                    stop.Dispose();
                    if (started && !finished)
                    {
                        Stop(process);
                        process.WaitForExit(2000);
                    }
                    if (feed != null) feed.GetAwaiter().GetResult();
                    process.Dispose();
                }
            }
        }
    }
}
