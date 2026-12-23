using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private sealed partial class ClipTimingChecks
        {
            private sealed class TransitionResult
            {
                internal double Start, Length;
                internal bool Covered;
                internal bool LiteralConflict;
                internal bool GradedExcerpt;
                internal string Notes;
                internal int Recognized;
            }

            private readonly Dictionary<Tuple<VideoItem, VideoItem, int>, TransitionResult> transitions =
                new Dictionary<Tuple<VideoItem, VideoItem, int>, TransitionResult>();
            private Dictionary<Tuple<VideoItem, VideoItem, int>, TransitionResult> excerptTransitions;

            // Two seeds for the same placement can have different evidence.
            // Keep the same eligibility boundary here as in the disk cache.
            private Dictionary<Tuple<VideoItem, VideoItem, int>, TransitionResult> TransitionCache(VideoItem source, VideoItem clip)
            {
                if (!CanGradeExcerpt(source, clip)) return transitions;
                if (excerptTransitions == null)
                    excerptTransitions = new Dictionary<Tuple<VideoItem, VideoItem, int>, TransitionResult>();
                return excerptTransitions;
            }

            internal int RecognizedTransitions(VideoItem source, VideoItem clip, int offset)
            {
                TransitionResult result;
                return TransitionCache(source, clip).TryGetValue(Tuple.Create(source, clip, offset), out result) &&
                    result != null ? result.Recognized : 0;
            }

            internal bool ExcludesLiteral(VideoItem source, VideoItem clip, int offset)
            {
                TransitionResult result;
                return TransitionCache(source, clip).TryGetValue(Tuple.Create(source, clip, offset), out result) &&
                    result != null && result.LiteralConflict;
            }

            // For equal native rates, a literal match would have to explain this same
            // clip picture using one of the nearby source pictures and one fixed color
            // profile. Test a superset of the timing check's quarter-second neighborhood.
            // One contradiction against every possibility saves a second decode.
            private static bool ContradictsAllPictures(SourceWindow window, byte[] clip, int first, int last)
            {
                if (first < 0) return false;
                window.Through(last);
                if (window.Get(first, 0) == null || window.Get(last, 0) == null) return false;
                for (int i = first; i <= last; i++)
                    for (int profile = 0; profile < NativePicture.ProfileCount; profile++)
                        if (SamePicture(window.Get(i, profile), clip)) return false;
                return true;
            }

            internal bool CheckTransitions(VideoItem source, VideoItem clip, int offset, CancellationToken cancel,
                Action<string> warn, out double start, out double seconds, out string notes)
            {
                var key = Tuple.Create(source, clip, offset);
                var results = TransitionCache(source, clip);
                TransitionResult found;
                if (!results.TryGetValue(key, out found))
                {
                    try
                    {
                        string path = EvidencePath(source, clip, offset, false);
                        found = Recall(path, source, clip, cancel);
                        // Never publish a fitted excerpt as an ordinary transition
                        // result, or use it without its qualifying direct match.
                        string gradedPath = null;
                        if (found == null && path != null && results == excerptTransitions)
                        {
                            gradedPath = Path.Combine(Path.GetDirectoryName(path),
                                MediaVersions.Hash("excerpt-grade-1.45|" + Path.GetFileName(path)) + ".check");
                            found = Recall(gradedPath, source, clip, cancel);
                        }
                        if (found == null)
                        {
                            try { found = ReadTransitions(source, clip, offset / (double)Rate, cancel); }
                            catch (FrameReadException failure)
                            {
                                if (!failure.IsTailOf(clip)) throw;
                                // Keep this proof separate from the normal transition model.
                                if (path != null) path = Path.Combine(Path.GetDirectoryName(path),
                                    MediaVersions.Hash("mp4-tail-1.36|" + Path.GetFileName(path)) + ".check");
                                found = Recall(path, source, clip, cancel) ??
                                    RecoverMp4End(source, clip, offset, failure.ReversedTailCount, cancel);
                                if (found == null || !found.Covered) throw;
                            }
                            Remember(found != null && found.GradedExcerpt ? gradedPath : path, found, cancel);
                        }
                    }
                    catch (Exception ex)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (!Recoverable(ex)) throw;
                        warnings.Report(source, clip, offset, ex, warn);
                        var read = ex as FrameReadException;
                        found = new TransitionResult { Notes = read == null
                            ? "Transition verification could not finish." : read.Describe(clip) };
                    }
                    results.Add(key, found);
                }
                start = found == null ? 0 : found.Start;
                seconds = found == null ? 0 : found.Length;
                notes = found == null ? null : found.Notes;
                if (found != null && found.Covered) RecordCoverage(source, clip);
                return found != null && found.Covered;
            }

            private sealed class SourceWindow
            {
                private readonly NativePicture[] ring;
                private readonly FrameReader reader;
                internal int Next;
                internal SourceWindow(int size, FrameReader reader)
                {
                    ring = new NativePicture[size];
                    this.reader = reader;
                }
                internal void Through(int index)
                {
                    while (Next <= index)
                    {
                        int slot = Next % ring.Length;
                        var picture = ring[slot] ?? (ring[slot] = new NativePicture(PictureBytes));
                        if (!reader.Read(picture.ForReading())) break;
                        Next++;
                    }
                }
                internal byte[] Get(int index, int profile)
                {
                    return index >= 0 && index < Next && index >= Next - ring.Length ? ring[index % ring.Length].Color(profile) : null;
                }
            }

            private sealed class Placement
            {
                internal int Offset, Profile;
                internal double Ratio, Phase;
                internal int At(int clipFrame) { return Offset + (int)Math.Floor(clipFrame * Ratio + Phase + .0000001); }
            }

            // Nominate one global color profile, sampling phase and source offset using
            // textured, matching pictures spread over the opening seconds. Every picture
            // (including the ones used for nomination) is then checked on this placement.
            private static Placement LocateTransitionBody(SourceWindow source, List<byte[]> head, int low, int high, double ratio)
            {
                int phases = 1;
                for (int denominator = 1; denominator <= 12; denominator++)
                    if (Math.Abs(ratio * denominator - Math.Round(ratio * denominator)) < .000001)
                    { phases = denominator; break; }
                double best = Double.MaxValue;
                Placement result = null;
                var probes = new List<int>();
                for (int i = 0; i < 13; i++)
                {
                    int n = i * (head.Count - 1) / 12;
                    int min = 255, max = 0;
                    for (int p = 0; p < PictureBytes; p += 29)
                    { int v = head[n][p]; min = Math.Min(v, min); max = Math.Max(v, max); }
                    if (max - min > 30 && !probes.Contains(n)) probes.Add(n);
                }
                if (probes.Count < 4) return null;
                for (int profile = 0; profile < NativePicture.ProfileCount; profile++)
                    for (int phase = 0; phase < phases; phase++)
                        for (int offset = low; offset <= high; offset++)
                        {
                            var placement = new Placement { Profile = profile, Offset = offset, Phase = phase / (double)phases, Ratio = ratio };
                            int close = 0;
                            double score = 0;
                            foreach (int n in probes)
                            {
                                var a = source.Get(placement.At(n), profile);
                                if (a == null) { score = Double.MaxValue; break; }
                                int error = 0, total = 0;
                                for (int p = 0; p < PictureBytes; p += 29) { error += Math.Abs(a[p] - head[n][p]); total++; }
                                double mean = error / (double)total;
                                if (mean < 4.5) close++;
                                score += Math.Min(12, mean);
                            }
                            if (close >= 4 && score < best) { best = score; result = placement; }
                        }
                return result;
            }

            private sealed class TransitionRun
            {
                internal int Begin, End, PriorSourceFrame;
                internal byte[] PriorSource, PriorClip, NextSource, NextClip;
                internal readonly List<byte[]> Sources = new List<byte[]>(), Clips = new List<byte[]>(),
                    Anchors = new List<byte[]>(), PrecedingSources = new List<byte[]>();
            }

            private TransitionResult ReadTransitions(VideoItem source, VideoItem clip, double shift, CancellationToken cancel)
            {
                if (source.ExternalMediaDependencies || clip.ExternalMediaDependencies || source.ToolVersion == null ||
                    clip.ToolVersion == null || !(clip.Duration > 0 && source.Duration > 0 &&
                    source.Duration * Rate <= MaxFrames && shift >= -.25 && shift < source.Duration)) return null;
                bool same = Math.Abs(clip.FrameRate - source.FrameRate) * clip.Duration < .1;
                double fps = same ? clip.FrameRate : NativeRate(clip.FrameRate);
                double sourceFps = same ? fps : NativeRate(source.FrameRate);
                if (!(fps >= 4 && fps <= 120 && sourceFps >= 4 && sourceFps <= 120)) return null;
                if (clip.Duration - source.Duration > 1 / Math.Max(fps, sourceFps) + .003) return null;
                double ratio = sourceFps / fps;
                int before = Math.Max(0, (int)Math.Floor((shift - 2) * sourceFps));
                double seek = Math.Max(0, before / sourceFps - .0001);
                int low = Math.Max(0, (int)Math.Floor((shift - .25) * sourceFps) - before);
                int high = (int)Math.Ceiling((shift + .25) * sourceFps) - before + 1;
                int headCount = Math.Max(6, (int)Math.Ceiling(Math.Min(8, clip.Duration * .4) * fps));
                int clipLimit = (int)Math.Ceiling(clip.Duration * fps) + 4;
                int context = (int)Math.Ceiling(1.5 * sourceFps);
                int sourceLimit = high + (int)Math.Ceiling(clip.Duration * sourceFps) + context + 4;
                using (var clipFile = Hold(clip, cancel))
                using (var sourceFile = Hold(source, cancel))
                using (var pair = frames == null ? null : frames.OpenPair(decoder, clip, fps, clipLimit,
                    source, seek, sourceFps, sourceLimit, cancel))
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    deadline.CancelAfter(IdleMilliseconds);
                    using (var shorter = new FrameReader(decoder, clip, 0, fps, clipLimit, deadline, pair == null ? null : pair.TakeClip()))
                    using (var longer = new FrameReader(decoder, source, seek, sourceFps, sourceLimit, deadline, pair == null ? null : pair.TakeSource()))
                    {
                        int headEnd = high + (int)Math.Ceiling(headCount * ratio);
                        var window = new SourceWindow(headEnd + 2 * context + 3, longer);
                        var head = new List<byte[]>();
                        while (head.Count < headCount)
                        {
                            var p = new byte[PictureBytes];
                            if (!shorter.Read(p)) break;
                            head.Add(p);
                        }
                        if (head.Count < 6) return null;
                        window.Through(headEnd);
                        var place = LocateTransitionBody(window, head, low, high, ratio);
                        if (place == null)
                        {
                            if (!CanGradeExcerpt(source, clip)) return null;
                            return ReadGradedExcerpt(source, clip, shift, seek, low, high, fps,
                                head, window, shorter, longer, clipLimit, sourceLimit, cancel);
                        }
                        var runs = new List<TransitionRun>();
                        var interpolation = new InterpolationCheck();
                        var openingGap = new List<byte[]>();
                        TransitionRun open = null;
                        var picture = new byte[PictureBytes];
                        var priorClip = new byte[PictureBytes];
                        int i = 0, altered = 0, priorSource = -1;
                        bool literalConflict = false;
                        while (i < head.Count || shorter.Read(picture))
                        {
                            if ((i & 31) == 0) cancel.ThrowIfCancellationRequested();
                            if (i + 1 >= clipLimit) throw new IOException("More native pictures than expected.");
                            var b = i < head.Count ? head[i] : picture;
                            int index = place.At(i - interpolation.Count);
                            window.Through(index);
                            var a = window.Get(index, place.Profile);
                            if (a == null) return null;
                            bool different = !SamePicture(a, b);
                            if (same && open == null && interpolation.Observe(different,
                                priorSource >= 0 ? window.Get(priorSource, place.Profile) : null, priorClip, a, b, i, fps))
                            {
                                // The intermediate picture consumes no source frame. The
                                // next actual picture must still match the same source index.
                                i++;
                                continue;
                            }
                            // A blank hold can pass through a black source frame before the
                            // source cuts away. Keep that uninterrupted hold in the same run.
                            if (different || (open != null && NeutralHold(b)))
                            {
                                if (open == null)
                                {
                                    if (runs.Count >= 8)
                                        return new TransitionResult { Notes = "Too many differences to verify the complete clip." };
                                    open = new TransitionRun { Begin = i, PriorSourceFrame = priorSource,
                                        PriorClip = i == 0 ? null : (byte[])priorClip.Clone(),
                                        PriorSource = i == 0 ? null : (byte[])window.Get(priorSource, place.Profile).Clone() };
                                    CaptureAnchors(open, window, index - context, index, place.Profile);
                                    if (i == 0) open.PrecedingSources.AddRange(open.Anchors);
                                    runs.Add(open);
                                }
                                if (++altered > Math.Min(24 * fps, clip.Duration * fps * .35))
                                    return new TransitionResult { Notes = "The differing footage exceeds the transition check." };
                                if (same && !literalConflict && different &&
                                    (i == open.Begin || i - open.Begin == (int)Math.Ceiling(fps * .2)))
                                    literalConflict = ContradictsAllPictures(window, b, low + i - 2, high + i + 2);
                                open.Sources.Add((byte[])a.Clone()); open.Clips.Add((byte[])b.Clone()); open.End = i + 1;
                            }
                            else if (open != null)
                            {
                                open.NextSource = (byte[])a.Clone(); open.NextClip = (byte[])b.Clone();
                                window.Through(index + context);
                                CaptureAnchors(open, window, index, index + context, place.Profile);
                                open = null;
                            }
                            if (open == null && runs.Count == 1 && runs[0].Begin == 0 &&
                                i < head.Count && i < 5 * fps)
                                openingGap.Add((byte[])a.Clone());
                            Buffer.BlockCopy(b, 0, priorClip, 0, PictureBytes);
                            priorSource = index; i++;
                        }
                        if (i < 6) return null;
                        if (!interpolation.Finished(i))
                            return new TransitionResult { Notes = "Unverified difference after interpolated frame." };
                        window.Through(sourceLimit);
                        if (longer.FirstIrregular <= priorSource || shorter.FirstIrregular != Int32.MaxValue) return null;
                        double stop = CheckPictureSpan(clip, shorter, i, clipLimit, fps, cancel);
                        double start = seek + longer.FirstTime + place.Offset / sourceFps - shorter.FirstTime;
                        // A container's audio preroll can put the first video PTS a
                        // fraction of a frame after zero. No picture was skipped here.
                        if (interpolation.Count > 0 && seek == 0 && place.Offset == 0 && start < 0 && start >= -1 / fps)
                            start = 0;
                        if (start < -.003 || Math.Abs(start - shift) > .25 + .003) return null;
                        start = Math.Max(0, start);
                        double length = Math.Min(Math.Min(stop, clip.Duration), source.Duration - start);
                        if (clip.Duration - length > ExcerptGroups.EdgeTolerance(clip)) return null;
                        var notes = new List<string>();
                        bool covered = true;
                        interpolation.Describe(notes, shorter.FirstTime, fps);
                        int recognized = interpolation.Count;
                        for (int n = 0; n < runs.Count; n++)
                        {
                            cancel.ThrowIfCancellationRequested();
                            var run = runs[n];
                            string label = null;
                            if (same && n == 0 && run.Begin == 0 && runs.Count > 1 &&
                                runs[1].End <= Math.Min(5 * fps, head.Count) && runs[1].NextClip != null &&
                                openingGap.Count == runs[1].Begin - run.End && interpolation.Count == 0)
                            {
                                // Differently timed fades can share a stretch of black.
                                // Include every intervening picture when testing the two stills.
                                var second = runs[1];
                                var opening = new TransitionRun { End = second.End, NextSource = second.NextSource,
                                    NextClip = second.NextClip };
                                opening.PrecedingSources.AddRange(run.PrecedingSources);
                                opening.Sources.AddRange(run.Sources);
                                opening.Sources.AddRange(openingGap);
                                opening.Sources.AddRange(second.Sources);
                                opening.Clips.AddRange(head.GetRange(0, second.End));
                                if (RecognizedStillOpening(opening, fps))
                                { label = "Opening fades"; run = opening; n++; }
                            }
                            // Two differently paced fades can briefly have the same opacity.
                            // Join them only if one model also verifies the matching seam frame.
                            if (label == null && n + 1 < runs.Count && runs[n + 1].Begin == run.End + 1)
                            {
                                var next = runs[n + 1];
                                var merged = new TransitionRun { Begin = run.Begin, End = next.End,
                                    PriorSourceFrame = run.PriorSourceFrame, PriorSource = run.PriorSource, PriorClip = run.PriorClip,
                                    NextSource = next.NextSource, NextClip = next.NextClip };
                                merged.Sources.AddRange(run.Sources); merged.Sources.Add(run.NextSource); merged.Sources.AddRange(next.Sources);
                                merged.Clips.AddRange(run.Clips); merged.Clips.Add(run.NextClip); merged.Clips.AddRange(next.Clips);
                                merged.Anchors.AddRange(run.Anchors); merged.Anchors.AddRange(next.Anchors);
                                label = ClassifyTransition(merged, fps);
                                if (label != null) { run = merged; n++; }
                            }
                            if (label == null) label = ClassifyTransition(run, fps);
                            if (label == null && same && interpolation.Count == 0)
                                label = EdgeTransition(run, fps, decoder, clip, shorter.FirstTime, deadline);
                            if (label == null && run.PriorSource != null && run.NextSource != null && Math.Abs(ratio - 1) < .000001)
                            {
                                var a = new List<byte[]>(run.Sources); var b = new List<byte[]>(run.Clips);
                                a.Insert(0, run.PriorSource); b.Insert(0, run.PriorClip);
                                a.Add(run.NextSource); b.Add(run.NextClip);
                                if (RecognizedZoom(a, b, decoder, source,
                                    seek + longer.FirstTime + run.PriorSourceFrame / sourceFps, clip,
                                    shorter.FirstTime + (run.Begin - 1) / fps, sourceFps, deadline))
                                    label = "Zoom transition";
                            }
                            if (label == null) { covered = false; label = "Unverified difference"; }
                            else recognized++;
                            double begin = Math.Max(0, shorter.FirstTime + run.Begin / fps);
                            double end = Math.Min(clip.Duration, shorter.FirstTime + run.End / fps);
                            notes.Add(label + " " + TransitionTime(begin) + "–" + TransitionTime(end));
                        }
                        return new TransitionResult { Start = start, Length = length, Covered = covered, Recognized = recognized,
                            LiteralConflict = literalConflict && longer.FirstIrregular == Int32.MaxValue &&
                                Math.Abs(longer.FirstTime) <= 1 / fps + .003,
                            Notes = notes.Count == 0 ? null : String.Join(" · ", notes) };
                    }
                }
            }

            private static void CaptureAnchors(TransitionRun run, SourceWindow window, int first, int last, int profile)
            {
                for (int index = Math.Max(0, first); index < last && index < window.Next; index++)
                {
                    var p = window.Get(index, profile);
                    if (p != null) run.Anchors.Add((byte[])p.Clone());
                }
            }

            private static string TransitionTime(double seconds)
            {
                int ticks = (int)Math.Round(seconds * 100);
                return String.Format(CultureInfo.InvariantCulture, "{0}:{1:00}.{2:00}", ticks / 6000, ticks / 100 % 60, ticks % 100);
            }
        }
    }
}
