using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        // A cut or fade can split a genuine excerpt into several strict runs. A verified
        // run (including a scene-variant run) gives us a single alignment to check against
        // the shorter video's pictures. Sampled timelines nominate the placement,
        // but cannot rule out a single inserted picture between two samples.
        private static void VerifySourceClips(List<Timeline> lines, List<PartialPair> matches, string decoder,
            IProgress<ScanProgress> progress, CancellationToken cancel, Action<string> warn, VerifiedFrameCache frames)
        {
            var timelines = lines.ToDictionary(line => line.Video);
            var plan = new VerificationPlan();
            foreach (var match in matches)
            {
                cancel.ThrowIfCancellationRequested();
                var key = SourceClipKey(match);
                plan.Add(key, new VerificationStep(key.Item1, key.Item2) { Seed = match }, true);
            }
            plan.Run("Verifying matched clips", progress, cancel,
                (first, token) => VerifySourcePair(first, timelines, decoder, token, frames), warn, matches);
            // Workers own their individual pairs. Only prune the shared list after joining.
            matches.RemoveAll(pair => pair.RollingCreditsOnly || pair.UnrelatedVariant);
        }

        private static void VerifySourcePair(VerificationStep first, Dictionary<VideoItem, Timeline> timelines,
            string decoder, CancellationToken cancel, VerifiedFrameCache frames)
        {
            // Preserve the last strict match in each direction, including a
            // later seed that an earlier variant needs to inspect or update.
            PartialPair direct = null, reverse = null;
            for (var step = first; step != null; step = step.Next)
            {
                cancel.ThrowIfCancellationRequested();
                if (step.Seed.IsSceneVariant) continue;
                if (step.Source == first.Source) direct = step.Seed;
                else reverse = step.Seed;
            }

            ClipTimingChecks timing = null;
            for (var step = first; step != null; step = step.Next)
            {
                cancel.ThrowIfCancellationRequested();
                var seed = step.Seed;
                var source = timelines[step.Source];
                var clip = timelines[step.Clip];
                double tolerance = ExcerptGroups.EdgeTolerance(clip.Video);
                bool excerpt = ExcerptGroups.HasSourceDuration(source.Video, clip.Video);
                // Two short transitions can split a continuous clip into three runs.
                // This only nominates a placement; the full native sequence must pass.
                bool substantial = seed.Seconds >= clip.Video.Duration / 3;
                if (!excerpt && !substantial) continue;

                var literal = step.Source == first.Source ? direct : reverse;
                double shift = SourceClipShift(seed, source.Video);
                if (literal != null && literal != seed && !literal.RequiresFootageReview && clip.Video.Duration - literal.Seconds <= tolerance &&
                    Math.Abs(SourceClipShift(literal, source.Video) - shift) <= .5) continue;
                if (timing == null) timing = new ClipTimingChecks(decoder, frames);
                timing.Current = step;
                Action<string> warn = step.Warn;
                PartialPair verified = null;
                int offset;
                bool wholeSeed = excerpt && clip.Video.Duration - seed.Seconds <= tolerance;
                if (substantial && (TransitionCandidate(source, clip, shift, cancel, warn, out offset) || wholeSeed))
                {
                    string unresolved;
                    VideoItem notedClip;
                    verified = CheckClipTransitions(source.Video, clip.Video, seed, offset, timing, excerpt, cancel, warn, out unresolved, out notedClip);
                    if (wholeSeed && verified == null && unresolved == null)
                        unresolved = "The complete clip could not be verified.";
                    if (unresolved != null)
                    {
                        seed.TransitionNotes = unresolved;
                        seed.TransitionClip = notedClip;
                        seed.RequiresFootageReview = true;
                        if (literal != null && Math.Abs(SourceClipShift(literal, source.Video) - shift) <= .5)
                        {
                            literal.TransitionNotes = unresolved;
                            literal.TransitionClip = notedClip;
                            literal.RequiresFootageReview = true;
                        }
                        continue;
                    }
                }
                if (verified == null)
                {
                    if (!excerpt || clip.Video.Duration - seed.Seconds <= tolerance || seed.RequiresFootageReview) continue;
                    verified = VerifyClipAlignment(source, clip, seed, shift, timing, cancel, warn);
                }
                if (verified == null)
                {
                    // Recover only the second measured range. Never extend the
                    // first one, fill the gap, or record that the clip is covered.
                    if (seed.PendingCompanion != null && !seed.RequiresFootageReview &&
                        timing.CheckSceneGap(source.Video, clip.Video, seed, shift, cancel, warn))
                        seed.CompanionRange = seed.PendingCompanion;
                    continue;
                }
                if (excerpt)
                {
                    // Carry the direct, directional proof into parallel ordinary
                    // groups, including a literal match with no transition note.
                    verified.TransitionClip = clip.Video;
                    verified.ProtectTransitionSource = true;
                }
                if (literal == null)
                {
                    // A directly confirmed pair can support a source group even when
                    // the scene-variant group also contains indirect costume variants.
                    step.Added = verified;
                    if (step.Source == first.Source) direct = verified;
                    else reverse = verified;
                }
                else
                {
                    // Preserve a separate, legitimate alignment for repeated footage.
                    PartialPair target = Math.Abs(SourceClipShift(literal, source.Video) - shift) <= .5 ? literal : seed;
                    bool forward = target.A == verified.A;
                    target.StartA = forward ? verified.StartA : verified.StartB;
                    target.StartB = forward ? verified.StartB : verified.StartA;
                    target.Seconds = verified.Seconds;
                    target.PreviewOffset = verified.PreviewOffset;
                    target.TransitionNotes = verified.TransitionNotes;
                    target.TransitionClip = verified.TransitionClip;
                    target.ProtectTransitionSource = verified.ProtectTransitionSource;
                    target.RequiresFootageReview = false;
                }
            }
            // A lone accepted alignment is a timing hint. A second placement
            // or evidence of an edit makes the length comparison ambiguous.
            if (first.Next == null && first.Added == null)
            {
                var seed = first.Seed;
                if (MayBeRollingCredits(seed, timelines[seed.A], timelines[seed.B], cancel, first.Warn))
                {
                    if (timing == null) timing = new ClipTimingChecks(decoder, frames);
                    if (timing.OnlyRollingCredits(seed, cancel, first.Warn))
                    {
                        seed.RollingCreditsOnly = true;
                        return;
                    }
                }
                CheckMainContent(first.Seed, timelines[first.Source], timelines[first.Clip], cancel, first.Warn);
                if (first.Seed.MainContent != null)
                {
                    if (timing == null) timing = new ClipTimingChecks(decoder, frames);
                    if (!timing.CheckTitlePadding(first.Source, first.Clip, first.Seed.MainContent,
                        SourceClipShift(first.Seed, first.Source), cancel, first.Warn)) first.Seed.MainContent = null;
                }
                if (seed.CheckVariantPictures && seed.MainContent == null && !seed.RequiresFootageReview &&
                    seed.TransitionClip == null && !seed.ProtectTransitionSource &&
                    seed.CompanionRange == null && seed.PendingCompanion == null)
                {
                    if (timing == null) timing = new ClipTimingChecks(decoder, frames);
                    seed.UnrelatedVariant = timing.UnrelatedVariant(seed, cancel, first.Warn);
                }
            }
        }

        private static PartialPair CheckClipTransitions(VideoItem source, VideoItem clip, PartialPair seed, int offset,
            ClipTimingChecks timing, bool excerpt, CancellationToken cancel, Action<string> warn, out string unresolved, out VideoItem notedClip)
        {
            unresolved = null;
            notedClip = clip;
            string notes;
            double start, seconds;
            bool covered = timing.CheckTransitions(source, clip, offset, cancel, warn, out start, out seconds, out notes);
            if (covered && String.IsNullOrEmpty(notes))
                return excerpt ? CoveredClip(source, clip, seed, start, 0, seconds) : null;

            // Differing cadence can put alternate frames on either side of this fixed
            // placement. A complete literal sequence overrides that apparent discrepancy.
            if (!covered && (notes != null || (excerpt && clip.Duration - seed.Seconds <= ExcerptGroups.EdgeTolerance(clip))) &&
                !timing.ExcludesLiteral(source, clip, offset) &&
                timing.Check(source, clip, offset, cancel, warn, out start, out seconds))
                return excerpt ? CoveredClip(source, clip, seed, start, 0, seconds) : null;

            // Equal-duration copies have no intrinsic source order. For example, a
            // black frame in a fade can be proved from the clear original, but gives
            // no information about what the original shows. Check both directions.
            double otherStart = 0, otherSeconds = 0;
            string otherNotes = null;
            double frameTime = 1 / Math.Max(4, Math.Max(source.FrameRate, clip.FrameRate));
            bool reverse = !excerpt && source.Duration - clip.Duration <= frameTime + .003 && offset == 0 &&
                timing.CheckTransitions(clip, source, 0, cancel, warn, out otherStart, out otherSeconds, out otherNotes);
            if (!covered && !reverse)
            {
                unresolved = notes;
                if (otherNotes != null && (notes == null ||
                    timing.RecognizedTransitions(clip, source, 0) > timing.RecognizedTransitions(source, clip, offset)))
                {
                    unresolved = otherNotes;
                    notedClip = source;
                }
                return null;
            }
            if (!covered && String.IsNullOrEmpty(otherNotes)) return null;
            var verified = covered ? CoveredClip(source, clip, seed, start, 0, seconds) :
                CoveredClip(clip, source, seed, otherStart, 0, otherSeconds);
            verified.TransitionNotes = covered ? notes : otherNotes;
            verified.TransitionClip = covered ? clip : source;
            verified.ProtectTransitionSource = !excerpt && !(covered && reverse);
            return verified;
        }

        private static Tuple<VideoItem, VideoItem> SourceClipKey(PartialPair pair)
        {
            return pair.A.Duration >= pair.B.Duration ? Tuple.Create(pair.A, pair.B) : Tuple.Create(pair.B, pair.A);
        }

        private static double SourceClipShift(PartialPair pair, VideoItem source)
        {
            return pair.A == source ? pair.StartA - pair.StartB : pair.StartB - pair.StartA;
        }

        private static PartialPair VerifyClipAlignment(Timeline source, Timeline clip, PartialPair seed,
            double shift, ClipTimingChecks timing, CancellationToken cancel, Action<string> warn)
        {
            int offset = (int)Math.Round(shift * Rate);
            int first = Math.Max(0, -offset), last = Math.Min(clip.Frames, source.Frames - offset);
            double sourceStart = (first + offset) / (double)Rate, clipStart = first / (double)Rate;
            double seconds = Math.Min((last - first) / (double)Rate,
                Math.Min(clip.Video.Duration - clipStart, source.Video.Duration - sourceStart));
            if (Math.Abs(clip.Frames / (double)Rate - clip.Video.Duration) > 1.0 / Rate ||
                clip.Video.Duration - seconds > ExcerptGroups.EdgeTolerance(clip.Video) || seconds <= seed.Seconds) return null;
            // An actual sampled picture outside the source is positive evidence, even
            // inside the timing tolerance. Only accept padding held at the matched edge.
            if (first > 0 && !HeldClipEdge(clip, 0, first + 1, first, warn)) return null;
            if (last < clip.Frames && !HeldClipEdge(clip, last - 1, clip.Frames - last + 1, 0, warn)) return null;

            var sourceMotion = new GradedMotion();
            var clipMotion = new GradedMotion();
            int count = last - first, blocks = Math.Max(1, count / (8 * Rate));
            int pictures = 0, motions = 0, contraryMotion = 0, blockFirst = first, block = 0;
            // These limits shortlist an alignment for the full-frame check. A coarse
            // disagreement can never be overruled by the neighboring samples alone.
            int conflicts = 0, conflictLimit = Math.Min(64, Math.Max(2, count / 10));
            bool substantialSeed = seed.Seconds >= clip.Video.Duration * .5;
            // Read bounded sections of the existing cache files. Include adjacent frames
            // for sampling phase jitter and one second of history for measuring motion.
            for (int begin = first; begin < last; begin += 512)
            {
                cancel.ThrowIfCancellationRequested();
                int end = Math.Min(last, begin + 512);
                int history = Math.Max(first, begin - Rate - 1);
                int limit = Math.Min(last, end + 1);
                byte[] a = Load(source, history + offset, limit - history, warn);
                byte[] b = Load(clip, history, limit - history, warn);
                if (a == null || b == null) return null;
                for (int tick = begin; tick < end; tick++)
                {
                    if ((tick & 63) == 0) cancel.ThrowIfCancellationRequested();
                    int pos = tick - history;
                    int agreement = ClipPictureAgreement(a, pos, b, pos);
                    if (agreement == 0 && tick > first) agreement = ClipPictureAgreement(a, pos - 1, b, pos);
                    if (agreement == 0 && tick + 1 < last) agreement = ClipPictureAgreement(a, pos + 1, b, pos);
                    if (agreement == 0 && (!substantialSeed || ++conflicts > conflictLimit)) return null;
                    if (agreement == 2) pictures++;
                    if (tick >= first + Rate)
                    {
                        sourceMotion.Read(a, pos);
                        clipMotion.Read(b, pos);
                        double motion = sourceMotion.Agreement(clipMotion);
                        bool moving = Math.Max(sourceMotion.Energy, clipMotion.Energy) >= 256;
                        if (moving && motion < .35 && tick > first + Rate)
                        {
                            sourceMotion.Read(a, pos - 1);
                            motion = Math.Max(motion, sourceMotion.Agreement(clipMotion));
                        }
                        if (moving && motion < .35 && tick + 1 < last)
                        {
                            sourceMotion.Read(a, pos + 1);
                            motion = Math.Max(motion, sourceMotion.Agreement(clipMotion));
                        }
                        // A nearly identical background must not conceal different action
                        // in the middle of an otherwise matching interval.
                        contraryMotion = moving && motion < .35 ? contraryMotion + 1 : 0;
                        if (contraryMotion >= Rate && (!substantialSeed || contraryMotion >= 2 * Rate)) return null;
                        if (motion >= .75) motions++;
                    }
                    if (tick + 1 == first + (long)(block + 1) * count / blocks)
                    {
                        // Flat backgrounds, logos and fades can bridge a transition,
                        // but neither the internals nor the ends can be proved by these alone.
                        int blockSize = tick + 1 - blockFirst;
                        if (motions < 2) return null;
                        if (pictures * 3 < blockSize * 2 && (!substantialSeed || pictures * 2 < blockSize)) return null;
                        pictures = 0; motions = 0; block++; blockFirst = tick + 1;
                    }
                }
            }
            // A near-complete sampled sequence may hide a cut between samples.
            // Only report full coverage after verifying every picture.
            if (!timing.Check(source.Video, clip.Video, offset, cancel, warn, out sourceStart, out seconds))
                return null;
            clipStart = 0;
            return CoveredClip(source.Video, clip.Video, seed, sourceStart, clipStart, seconds);
        }

        private static PartialPair CoveredClip(VideoItem source, VideoItem clip, PartialPair seed, double sourceStart,
            double clipStart, double seconds)
        {
            bool forward = seed.A == source;
            double preview = (forward ? seed.StartB : seed.StartA) + seed.PreviewOffset - clipStart;
            return new PartialPair { A = source, B = clip, StartA = sourceStart, StartB = clipStart,
                Seconds = seconds, PreviewOffset = Math.Max(0, Math.Min(seconds - .01, preview)), MeanError = seed.MeanError,
                MotionA = forward ? seed.MotionA : seed.MotionB, MotionB = forward ? seed.MotionB : seed.MotionA };
        }

        private static bool HeldClipEdge(Timeline clip, int first, int count, int boundary, Action<string> warn)
        {
            var pixels = Load(clip, first, count, warn);
            if (pixels == null) return false;
            for (int f = 0; f < count; f++)
                for (int p = 0; p < FrameBytes; p++)
                    if (Math.Abs(pixels[f * FrameBytes + p] - pixels[boundary * FrameBytes + p]) > 6) return false;
            return true;
        }

        // The RGB error in each quadrant catches localized differences. Centering each
        // channel separately also checks picture structure despite mild color changes.
        // Return 2 for a textured match, 1 for compatible low-detail frames, 0 for a contradiction.
        private static int ClipPictureAgreement(byte[] a, int frameA, byte[] b, int frameB)
        {
            const int cells = Width * Height, quadrantBytes = FrameBytes / 4;
            int startA = frameA * FrameBytes, startB = frameB * FrameBytes;
            int totalError = 0, maxError = 0;
            for (int y = 0; y < Height; y += Height / 2)
                for (int x = 0; x < Width; x += Width / 2)
                {
                    int error = 0;
                    for (int row = y; row < y + Height / 2; row++)
                    {
                        int pixel = (row * Width + x) * 3;
                        for (int j = pixel; j < pixel + Width / 2 * 3; j++)
                            error += Math.Abs(a[startA + j] - b[startB + j]);
                    }
                    if (error > quadrantBytes * 20) return 0;
                    maxError = Math.Max(error, maxError);
                    totalError += error;
                }
            if (totalError > FrameBytes * 13) return 0;
            double varianceA = 0, varianceB = 0, covariance = 0;
            for (int channel = 0; channel < 3; channel++)
            {
                int sumA = 0, sumB = 0, aa = 0, bb = 0, ab = 0;
                for (int p = channel; p < FrameBytes; p += 3)
                {
                    int left = a[startA + p], right = b[startB + p];
                    sumA += left; sumB += right;
                    aa += left * left; bb += right * right; ab += left * right;
                }
                varianceA += cells * aa - sumA * sumA;
                varianceB += cells * bb - sumB * sumB;
                covariance += cells * ab - sumA * sumB;
            }
            if (Math.Min(varianceA, varianceB) < 3.0 * cells * cells * 36)
                return totalError <= FrameBytes * 7 && maxError <= quadrantBytes * 13 ? 1 : 0;
            return covariance > 0 && covariance * covariance >= .92 * .92 * varianceA * varianceB ? 2 : 0;
        }
    }
}
