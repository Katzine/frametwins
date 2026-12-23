using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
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
    internal sealed class PartialPair
    {
        public VideoItem A, B;
        public double StartA, StartB, Seconds, PreviewOffset;
        public double MeanError;
        public bool IsSceneVariant;
        // Another independently accepted stretch of this same variant. Never
        // extend the seed used for scene membership or native coverage checks.
        internal PartialPair CompanionRange;
        // A failed coarse gap check can request a bounded native-frame retry.
        // A pending range has no effect on the graph, reports or coverage.
        internal PartialPair PendingCompanion;
        internal BodyMatch MainContent;
        public MotionSamples MotionA, MotionB;
        internal string TransitionNotes;
        internal VideoItem TransitionClip;
        internal bool RequiresFootageReview;
        internal bool ProtectTransitionSource;
        internal bool DifferentBefore, DifferentAfter, AfterSharedSlate, VerifiedClosing;
        internal bool OpeningRangeOnly;
        internal bool RollingCreditsOnly;
        internal bool CheckVariantPictures, UnrelatedVariant;
        // Grouping evidence only. Keep the original ranges for clip verification.
        internal VariantAlignment Alignment;
    }

    // Collect evidence for one pair. A loop in an opening or closing animation may
    // also match at a shifted offset, before either matcher discovers its boundary.
    internal sealed class PartialEdgeMatches
    {
        private const double EdgeSlack = 2;
        private const double QuietPadding = 8;
        internal const double LongBumper = 15;
        private const double ClosingAllowance = 22, EndCardWindow = 25;
        private readonly Boundary opening = new Boundary(), closing = new Boundary();
        private List<PartialPair> nearEdges;
        internal bool HasNearEdges { get { return nearEdges != null; } }
        internal bool HasVerifiedClosing { get { return closing.Verified; } }

        private sealed class Boundary
        {
            private double extentA, extentB;
            internal bool Verified { get; private set; }

            internal void Extend(double a, double b, bool verified)
            {
                extentA = Math.Max(extentA, a);
                extentB = Math.Max(extentB, b);
                Verified |= verified;
            }

            internal bool Contains(double gapA, double gapB, double length, double drift)
            {
                // One file may run an extra loop. Require a verified boundary and
                // confinement on at least one side, allowing a little fade/cut drift.
                return extentA > 0 && (gapA + length <= extentA + drift || gapB + length <= extentB + drift);
            }

            internal bool Inside(double a, double b, PartialPair p)
            {
                // An extra loop can extend one copy of a title. Both passages must
                // reach the verified boundary; an occurrence elsewhere still qualifies.
                return Verified && a <= extentA + .25 && b <= extentB + .25 &&
                    Contains(a, b, p.Seconds, Drift(p));
            }

            internal bool HasExtent { get { return extentA > 0; } }

            internal bool CanContinue(PartialPair p)
            {
                if (!HasExtent || p.StartA + p.Seconds <= extentA || p.StartB + p.Seconds <= extentB) return false;
                // A shared main scene can follow the same ident and have different
                // credits. Short trailing edits alone cannot establish a second title.
                double tail = Math.Min(Tail(p.A, p.StartA, p.Seconds), Tail(p.B, p.StartB, p.Seconds));
                double minimum = Math.Min(p.A.Duration, p.B.Duration) <= 30 ? 4 : 6;
                if (tail + .25 < Math.Min(ClosingAllowance, Math.Max(minimum, p.Seconds * .5))) return false;
                // Another seed can cover more of the same title section. A deep
                // overlap must continue on the alignment already established.
                double a = p.StartA - extentA, b = p.StartB - extentB;
                if (a < 0 && b < 0 && Math.Abs(a - b) <= .5) return true;
                return TitleGap(extentA, p.StartA, p.MotionA, p.IsSceneVariant) &&
                    TitleGap(extentB, p.StartB, p.MotionB, p.IsSceneVariant);
            }

            private static bool TitleGap(double end, double next, MotionSamples motion, bool variant)
            {
                // An ident can contain a quick cutaway or a still episode title. A
                // longer intervening moving scene makes the next match independent.
                double gap = next - end;
                if (gap < (variant ? -3 : -.5) || gap > 12) return false;
                if (gap <= 2.5) return true;
                if (motion == null) return false;
                int first = (int)Math.Ceiling((end + 1) * PartialMatcher.Rate);
                int count = (int)Math.Ceiling(next * PartialMatcher.Rate) - first;
                return (motion.Read(first) & ((1UL << count) - 1)) == 0;
            }
        }

        internal static double Limit(VideoItem video)
        {
            // A normal end card can take up most of a short upload. Reserve at least
            // one independently matchable scene before using the longer closing allowance.
            double body = video.Duration <= 30 ? 3 : 6;
            return Math.Min(90, Math.Max(video.Duration * .40, Math.Min(ClosingAllowance, video.Duration - body)));
        }
        private static double OriginalLimit(VideoItem a, VideoItem b)
        {
            return Math.Min(90, Math.Min(a.Duration, b.Duration) * .40);
        }
        internal static bool WithinLimit(VideoItem a, VideoItem b, double seconds)
        {
            return seconds <= OriginalLimit(a, b) ||
                (seconds >= LongBumper && seconds <= Math.Min(Limit(a), Limit(b)));
        }
        private static double Tail(VideoItem video, double start, double length) { return video.Duration - start - length; }
        private static double Drift(PartialPair p)
        {
            // Scene verification uses sliding windows. An extension needs enough
            // independent footage outside the known bumper to qualify on its own.
            return p.IsSceneVariant ? (Math.Min(p.A.Duration, p.B.Duration) <= 30 ? 4 : 6) - .25 : 1;
        }

        private static bool Near(double gapA, double gapB, PartialPair p, bool isOpening)
        {
            double drift = Drift(p);
            if (isOpening) return gapA + p.Seconds <= Math.Min(90, p.A.Duration * .40) + EdgeSlack + drift &&
                gapB + p.Seconds <= Math.Min(90, p.B.Duration * .40) + EdgeSlack + drift;
            return gapA + p.Seconds <= Math.Max(EndCardWindow, Limit(p.A) + QuietPadding) + drift &&
                gapB + p.Seconds <= Math.Max(EndCardWindow, Limit(p.B) + QuietPadding) + drift;
        }

        internal static bool AtEdge(double gap, double start, double length, MotionSamples motion, bool isOpening)
        {
            if (gap <= EdgeSlack) return true;
            if (isOpening)
            {
                if (motion == null) return false;
                double quiet = motion.QuietLeadSeconds;
                return gap <= quiet + (quiet >= EdgeSlack ? EdgeSlack : .25);
            }
            if (motion == null || (gap > QuietPadding && gap + length > EndCardWindow)) return false;
            // Motion samples compare with one second earlier. After an outro, skip
            // that history so the cut to a still end card does not count as action.
            int first = (int)Math.Ceiling((start + length + 1) * PartialMatcher.Rate);
            int end = (int)Math.Floor((start + length + gap) * PartialMatcher.Rate);
            if (first >= end) return false;
            while (end - first >= 64)
            {
                if (motion.Read(first) != 0) return false;
                first += 64;
            }
            return (motion.Read(first) & ((1UL << (end - first)) - 1)) == 0;
        }

        internal static bool NeedsBodyEvidence(PartialPair p)
        {
            return p.Seconds > OriginalLimit(p.A, p.B) &&
                p.MotionA != null && p.MotionB != null &&
                !SceneVariantMatcher.CoversWholeVideo(p.A.Duration, p.StartA, p.Seconds) &&
                !SceneVariantMatcher.CoversWholeVideo(p.B.Duration, p.StartB, p.Seconds) &&
                ((p.Seconds >= LongBumper && p.Seconds <= ClosingAllowance) ||
                 (StartsTogether(p) && (p.Seconds >= LongBumper || Math.Min(Tail(p.A, p.StartA, p.Seconds),
                    Tail(p.B, p.StartB, p.Seconds)) >= 4)));
        }

        private static bool StartsTogether(PartialPair p)
        {
            if (p.AfterSharedSlate) return true;
            bool left = AtEdge(p.StartA, p.StartA, p.Seconds, p.MotionA, true);
            bool right = AtEdge(p.StartB, p.StartB, p.Seconds, p.MotionB, true);
            if (left && right) return true;
            // A differently trimmed copy of the same title can start a few beats later.
            // The other file must start at its opening, and the overlap must be long.
            double crop = Math.Min(6, p.Seconds * .15);
            return p.Seconds >= LongBumper && ((left && p.StartB <= crop) || (right && p.StartA <= crop));
        }

        // A fading studio card can register motion in the first second. A later
        // animation is still part of the opening when it follows the same visible
        // card in both cuts and several widely separated parts of the bodies differ.
        internal static bool FollowsLeadingCards(PartialPair p)
        {
            if (Math.Max(p.StartA, p.StartB) <= EdgeSlack || p.StartA > 47 || p.StartB > 47 ||
                p.Seconds > .35 * Math.Min(p.A.Duration, p.B.Duration)) return false;
            double tail = Math.Min(Tail(p.A, p.StartA, p.Seconds), Tail(p.B, p.StartB, p.Seconds));
            if (tail < Math.Max(16, p.Seconds * 1.5)) return false;
            var left = p.MotionA.LeadingCards;
            var right = p.MotionB.LeadingCards;
            const int rate = PartialMatcher.Rate;
            return left != null && right != null && p.StartA * rate >= left.Sample && p.StartB * rate >= right.Sample &&
                p.StartA <= left.End / (double)rate + EdgeSlack && p.StartB <= right.End / (double)rate + EdgeSlack;
        }

        internal static void CheckSharedSlate(PartialPair p, Func<int,int,bool> sameCard, Func<int,int,bool> different)
        {
            const int rate = PartialMatcher.Rate;
            int left = p.MotionA.LeadingCards.Sample, right = p.MotionB.LeadingCards.Sample;
            if (!sameCard(left, right) || !sameCard(left + rate, right + rate)) return;
            double tail = Math.Min(Tail(p.A, p.StartA, p.Seconds), Tail(p.B, p.StartB, p.Seconds));
            int firstA = (int)Math.Round((p.StartA + p.Seconds) * rate);
            int firstB = (int)Math.Round((p.StartB + p.Seconds) * rate);
            int available = (int)Math.Floor(tail * rate);
            int misses = BodyDisagreements(firstA, firstB, available, rate, different);
            if (misses < 3 * rate)
            {
                // A few coincidentally similar poses can dominate one-second probes.
                // Retry only borderline short variants after a confirmed shared card.
                // Six window lengths leave four disjoint probes clear of both edges.
                const int window = 5 * rate;
                if (!p.IsSceneVariant || p.Seconds > 12 || misses < 2 * rate || available < 6 * window ||
                    BodyDisagreements(firstA, firstB, available, window, different) < 3 * window) return;
                // This evidence applies only to the tested range. Extending a
                // title boundary could hide a real scene just after the intro.
                p.OpeningRangeOnly = true;
                return;
            }
            p.AfterSharedSlate = true;
            p.DifferentAfter = true;
        }

        // Require differences in at least three separate regions at either scale.
        // Four times the window size is the number of cached observations.
        private static int BodyDisagreements(int firstA, int firstB, int available, int window,
            Func<int,int,bool> different)
        {
            int usable = available - window;
            int regions = 0, totalMisses = 0;
            for (int i = 1; i <= 4; i++)
            {
                int at = i * usable / 5, misses = 0;
                for (int frame = 0; frame < window; frame++)
                    if (different(firstA + at + frame, firstB + at + frame)) misses++;
                if (misses >= window / 2) regions++;
                totalMisses += misses;
            }
            return regions >= 3 ? totalMisses : 0;
        }

        internal static bool MayBeClosing(PartialPair p, int framesA, int framesB)
        {
            const int rate = PartialMatcher.Rate;
            double before = Math.Min(p.StartA, p.StartB);
            return before >= Math.Max(7, p.Seconds * .5) &&
                Math.Abs(framesA - p.A.Duration * rate) <= rate && Math.Abs(framesB - p.B.Duration * rate) <= rate &&
                Math.Max(Tail(p.A, p.StartA, p.Seconds), Tail(p.B, p.StartB, p.Seconds)) <= 45;
        }

        internal static void CheckClosing(PartialPair p, int endA, int endB, Func<int,int,bool> agrees)
        {
            // The motion match can finish while a shared logo is still visible.
            // Follow corresponding pictures to each final still or black padding.
            const int rate = PartialMatcher.Rate;
            int a = (int)Math.Round(p.StartA * rate), b = (int)Math.Round(p.StartB * rate);
            int length = (int)Math.Round(p.Seconds * rate);
            int tailA = Math.Max(0, endA - a - length), tailB = Math.Max(0, endB - b - length);
            if (Math.Abs(tailA - tailB) > 2 * rate) return;
            int common = Math.Min(tailA, tailB), before = Math.Min(a, b);
            // Different opening credits can lead into the same main film. Count
            // the entire aligned moving ending, including its dimmer continuation.
            if (2 * before < length + common) return;
            int misses = 0, run = 0;
            for (int i = 0; i < common; i++)
            {
                int x = a + length + i, y = b + length + i;
                if (agrees(x, y) || (y > 0 && agrees(x, y - 1)) || (y + 1 < endB && agrees(x, y + 1))) run = 0;
                else if (++misses > Math.Max(2, common / 5) || ++run >= rate) return;
            }
            // Color alone cannot distinguish a regrade from different main footage.
            // Require several separated disagreements before the matched ending.
            int regions = 0, totalMisses = 0;
            for (int i = 1; i <= 4; i++)
            {
                int at = i * (before - rate) / 5, different = 0;
                for (int f = 0; f < rate; f++)
                    if (!agrees(a - before + at + f, b - before + at + f)) different++;
                if (different >= rate / 2) regions++;
                totalMisses += different;
            }
            if (regions >= 3 && totalMisses >= 3 * rate) { p.VerifiedClosing = true; return; }

            // A shared opening can occupy most of the four earlier probes on
            // short videos. Check the moving intro and the moving body just
            // before the closing independently. Do not reject a main scene
            // that continues to the end or an isolated change of exposure.
            const int window = 4 * rate;
            if (before < 2 * window || before < length + common || length + common > ClosingAllowance * rate ||
                Math.Max(tailA, tailB) > rate || p.MotionA == null || p.MotionB == null) return;
            int opening = 0, differentBody = 0, movingLead = 0, movingBody = 0;
            for (int i = 0; i < window; i++)
            {
                int x = a - window + i, y = b - window + i;
                if (agrees(i, i))
                {
                    opening++;
                    if ((p.MotionA.Read(i) & p.MotionB.Read(i) & 1) != 0) movingLead++;
                }
                if (!agrees(x, y))
                {
                    differentBody++;
                    if ((p.MotionA.Read(x) & p.MotionB.Read(y) & 1) != 0) movingBody++;
                }
            }
            if (opening >= window - 1 && differentBody >= 3 * rate &&
                movingLead >= 2 * rate && movingBody >= 2 * rate) p.VerifiedClosing = true;
        }

        internal static void CheckShortBody(PartialPair p, Func<int, int, bool> different)
        {
            bool atStart = StartsTogether(p);
            bool atEnd = p.Seconds >= LongBumper && p.Seconds <= ClosingAllowance &&
                AtEdge(Tail(p.A, p.StartA, p.Seconds), p.StartA, p.Seconds, p.MotionA, false) &&
                AtEdge(Tail(p.B, p.StartB, p.Seconds), p.StartB, p.Seconds, p.MotionB, false);
            if (!atStart && !atEnd) return;
            bool titleLeads = atStart && p.MotionA.QuietLeadSeconds >= EdgeSlack && p.MotionB.QuietLeadSeconds >= EdgeSlack;
            p.DifferentBefore = !titleLeads && DifferentBody(p, true, different);
            p.DifferentAfter = DifferentBody(p, false, different) || (atStart && DifferentFollowingFootage(p, different));
        }

        internal static bool DifferentFollowingFootage(PartialPair p, Func<int,int,bool> different)
        {
            // Two different static title cards may precede the moving bodies. Check
            // several windows beyond the opening without decoding any additional video.
            const int rate = PartialMatcher.Rate, window = 4 * rate;
            int available = (int)Math.Floor(Math.Min(Tail(p.A, p.StartA, p.Seconds), Tail(p.B, p.StartB, p.Seconds)) * rate);
            int a = (int)Math.Round((p.StartA + p.Seconds) * rate), b = (int)Math.Round((p.StartB + p.Seconds) * rate);
            if (available < window) return false;
            int previous = -1;
            for (int i = 0; i <= 4; i++)
            {
                int first = i * (available - window) / 4;
                if (first == previous) continue;
                previous = first;
                int disagreements = 0;
                for (int t = first; t < first + window; t++)
                    if (different(a + t, b + t)) disagreements++;
                if (disagreements >= window - 1) return true;
            }
            return false;
        }

        private static bool DifferentBody(PartialPair p, bool before, Func<int,int,bool> different)
        {
            const int rate = PartialMatcher.Rate;
            double gap = before ? Math.Min(p.StartA, p.StartB) :
                Math.Min(Tail(p.A, p.StartA, p.Seconds), Tail(p.B, p.StartB, p.Seconds));
            int count = (int)Math.Floor(Math.Min(6, gap) * rate);
            if (count < rate) return false;
            int a = (int)Math.Round((before ? p.StartA : p.StartA + p.Seconds) * rate) - (before ? count : 0);
            int b = (int)Math.Round((before ? p.StartB : p.StartB + p.Seconds) * rate) - (before ? count : 0);
            int run = 0;
            bool movingA = false, movingB = false;
            for (int i = 0; i < count; i++)
            {
                if (!different(a + i, b + i)) { run = 0; movingA = movingB = false; continue; }
                run++;
                // For a passage after the match, the transition alone can register motion for one second.
                if (before || i >= rate)
                {
                    movingA |= (p.MotionA.Read(a + i) & 1) != 0;
                    movingB |= (p.MotionB.Read(b + i) & 1) != 0;
                }
                if (run >= rate && movingA && movingB) return true;
            }
            return false;
        }

        internal void RecordCorroborated(bool isOpening, PartialPair p)
        {
            if (!Protected(p)) RecordBoundary(isOpening, p, WithinLimit(p.A, p.B, p.Seconds));
        }

        private bool RecordBoundary(bool isOpening, PartialPair p, bool withinLimit)
        {
            double a = isOpening ? p.StartA : Tail(p.A, p.StartA, p.Seconds);
            double b = isOpening ? p.StartB : Tail(p.B, p.StartB, p.Seconds);
            if (isOpening)
            {
                if (!StartsTogether(p) || (p.Seconds > OriginalLimit(p.A, p.B) && !p.DifferentAfter)) return false;
            }
            else if (!p.VerifiedClosing)
            {
                if (!withinLimit && !(p.Seconds >= LongBumper && p.Seconds <= ClosingAllowance && p.DifferentBefore)) return false;
                if (!AtEdge(a, p.StartA, p.Seconds, p.MotionA, false) || !AtEdge(b, p.StartB, p.Seconds, p.MotionB, false)) return false;
            }
            (isOpening ? opening : closing).Extend(a + p.Seconds, b + p.Seconds,
                isOpening ? p.Seconds >= LongBumper || p.DifferentAfter : p.VerifiedClosing);
            return true;
        }

        internal bool Consider(PartialPair p)
        {
            if (Protected(p)) return true;
            bool withinLimit = WithinLimit(p.A, p.B, p.Seconds);
            if (RecordBoundary(true, p, withinLimit) || RecordBoundary(false, p, withinLimit)) return false;
            double tailA = Tail(p.A, p.StartA, p.Seconds), tailB = Tail(p.B, p.StartB, p.Seconds);
            if (opening.Inside(p.StartA, p.StartB, p) || closing.Inside(tailA, tailB, p)) return false;
            if (!opening.CanContinue(p) && Math.Min(p.StartA, p.StartB) > EdgeSlack &&
                !Near(p.StartA, p.StartB, p, true) && !Near(tailA, tailB, p, false) &&
                Math.Max(p.StartA, p.StartB) > p.Seconds + QuietPadding) return true;
            if (nearEdges == null) nearEdges = new List<PartialPair>();
            nearEdges.Add(p);
            return false;
        }

        internal void CompleteOpenings(IEnumerable<PartialPair> accepted, Func<PartialPair,bool> differentAfter)
        {
            if (!opening.HasExtent) return;
            var candidates = nearEdges == null ? accepted : nearEdges.Concat(accepted);
            // Seed alignments can arrive out of order. Follow the titles in playback
            // order, requiring independently different footage beyond each addition.
            foreach (var p in candidates.OrderBy(p => p.StartB).ThenBy(p => p.StartA).ThenByDescending(p => p.Seconds))
                if (!Protected(p) && opening.CanContinue(p) && differentAfter(p))
                    opening.Extend(p.StartA + p.Seconds, p.StartB + p.Seconds, true);
        }

        internal IEnumerable<PartialPair> EligibleNearEdges()
        {
            if (nearEdges == null) yield break;
            foreach (var p in nearEdges)
                if (!Suppresses(p)) yield return p;
        }

        internal bool Suppresses(PartialPair p)
        {
            if (Protected(p)) return false;
            double tailA = Tail(p.A, p.StartA, p.Seconds), tailB = Tail(p.B, p.StartB, p.Seconds);
            return opening.Inside(p.StartA, p.StartB, p) || closing.Inside(tailA, tailB, p) ||
                (Near(p.StartA, p.StartB, p, true) && opening.Contains(p.StartA, p.StartB, p.Seconds, Drift(p))) ||
                (Near(tailA, tailB, p, false) && closing.Contains(tailA, tailB, p.Seconds, Drift(p)));
        }

        private static bool Protected(PartialPair p)
        {
            return (!p.AfterSharedSlate && !p.VerifiedClosing && p.DifferentBefore && p.DifferentAfter) ||
                SceneVariantMatcher.CoversWholeVideo(p.A.Duration, p.StartA, p.Seconds) ||
                SceneVariantMatcher.CoversWholeVideo(p.B.Duration, p.StartB, p.Seconds);
        }
    }

    // One bit per quarter-second sample. All pairs involving a file share its bitmap.
    internal sealed class MotionSamples
    {
        public readonly ulong[] Words;
        private readonly int count;
        public MotionSamples(int frames) { count = frames; Words = new ulong[(frames + 63) / 64]; }
        private volatile int endingHold = -1;
        internal int EndingHold(Func<int,bool> blank, Func<int,int,bool> still)
        {
            if (endingHold >= 0) return endingHold;
            const int rate = PartialMatcher.Rate;
            int lower = Math.Max(0, count - 47 * rate), last = count - 1;
            while (last >= lower && blank(last)) last--;
            int first = last;
            while (first > lower && still(first - 1, last)) first--;
            int end = last - first >= rate ? first : last + 1;
            return endingHold = end;
        }
        internal sealed class SlateRun
        {
            internal readonly int Sample, End;
            internal SlateRun(int sample, int end) { Sample = sample; End = end; }
        }
        private static readonly SlateRun noSlate = new SlateRun(-1, -1);
        private volatile SlateRun leadingCards;
        internal SlateRun LeadingCards
        {
            get
            {
                var slates = leadingCards;
                if (slates == null) leadingCards = slates = FindLeadingCards();
                return slates == noSlate ? null : slates;
            }
        }

        private SlateRun FindLeadingCards()
        {
            const int rate = PartialMatcher.Rate;
            int limit = Math.Min(count, 45 * rate), sample = -1, end = 0;
            int frame = rate;
            while (frame < limit)
            {
                // The first still can begin after a short fade-in. Later cards
                // can have shorter holds on either side of a cut or crossfade.
                int lastStart = sample < 0 ? 3 * rate : end + 3 * rate + 2;
                while (frame < limit && (Read(frame) & 1) != 0) frame++;
                if (frame > lastStart) break;
                int start = frame;
                while (frame < limit && (Read(frame) & 1) == 0) frame++;
                // The bitmap compares frames one second apart. Three inactive
                // ticks can represent a 1.75-second hold between two fades.
                if (frame - start < (sample < 0 ? 3 * rate : rate - 1)) continue;
                if (sample < 0) sample = start + rate;
                end = frame;
            }
            return sample < 0 ? noSlate : new SlateRun(sample, end);
        }
        private int firstMovingFrame = -1;
        internal double QuietLeadSeconds
        {
            get
            {
                if (firstMovingFrame < 0)
                {
                    int frame = 0;
                    while (frame / 64 < Words.Length && Words[frame / 64] == 0) frame += 64;
                    if (frame / 64 < Words.Length)
                        while ((Words[frame / 64] & (1UL << (frame % 64))) == 0) frame++;
                    firstMovingFrame = frame;
                }
                return firstMovingFrame / (double)PartialMatcher.Rate;
            }
        }
        private ulong Word(int index) { return index < 0 || index >= Words.Length ? 0 : Words[index]; }
        public ulong Read(int frame)
        {
            int block = frame >> 6, shift = frame & 63;
            return shift == 0 ? Word(block) : (Word(block) >> shift) | (Word(block + 1) << (64 - shift));
        }
        public ulong ReadNearby(int frame)
        {
            // Allow one tick for independently rounded trims and playback frame rates.
            return Read(frame - 1) | Read(frame) | Read(frame + 1);
        }
    }

    internal static partial class PartialMatcher
    {
        // A quarter-second grid tolerates fractional trims and differing playback frame rates.
        internal const int Rate = 4;
        private const int Width = 12, Height = 8, FrameBytes = Width * Height * 3;
        private const int MaxFrames = 24 * 3600 * Rate, BatchFrames = 48000;
        private const int QueryWorkers = 4, QueryBlockSize = 128;
        private const int TimelineCacheEntries = 16384;
        private const long TimelineCacheBytes = 4L * 1024 * 1024 * 1024;
        private const long DescriptorCacheBytes = 544L * 1024 * 1024;
        private const int MaxBucket = 64;
        private static readonly int[][] Bands = BuildBands();

        private sealed class Timeline
        {
            public VideoItem Video;
            public string File;
            public string RawVersion;
            public FileStream PinnedRaw;
            public int Frames;
            public byte[] Data;
            public DarkFrame[] Dark;
            public QueryMemo Memo;
            public MotionSamples Motion;
        }

        // Sixty interior cells fit in one mask. Compare changes in the subject without
        // letting a large black border or a common change in exposure count as a match.
        private struct DarkFrame
        {
            public bool IsDark, PlainBackground, StrongSubject, MovingSubject;
            public int Edges, Motion;
            public uint PictureOrder;
            public ulong RightLight, RightDark, DownLight, DownDark, Brighter, Dimmer, Subject;
        }

        private static int Bits(ulong value)
        {
            value -= (value >> 1) & 0x5555555555555555UL;
            value = (value & 0x3333333333333333UL) + ((value >> 2) & 0x3333333333333333UL);
            return (int)((((value + (value >> 4)) & 0x0F0F0F0F0F0F0F0FUL) * 0x0101010101010101UL) >> 56);
        }

        private static DarkFrame[] DarkFrames(byte[] data, CancellationToken cancel, bool edgesOnly = false)
        {
            const int columns = Width - 2, cells = columns * (Height - 2);
            var frames = new DarkFrame[data.Length / FrameBytes];
            var history = new int[Rate + 1][];
            for (int i = 0; i < history.Length; i++) history[i] = new int[cells];
            var changes = new int[cells];
            for (int f = 0; f < frames.Length; f++)
            {
                if ((f & 255) == 0) cancel.ThrowIfCancellationRequested();
                int[] luma = history[f % history.Length];
                int sum = 0, n = 0;
                for (int y = 1; y < Height - 1; y++)
                    for (int x = 1; x < Width - 1; x++)
                    {
                        int p = f * FrameBytes + (y * Width + x) * 3;
                        int value = (data[p] + 2 * data[p + 1] + data[p + 2]) >> 2;
                        luma[n++] = value;
                        sum += value;
                    }
                var shape = new DarkFrame { IsDark = sum <= 64 * cells };
                if (!edgesOnly && f >= Rate)
                    shape.PictureOrder = GradedPictureOrder(luma, history[(f - Rate) % history.Length], data, f*FrameBytes);
                // A small moving subject can be the only content on a plain stage or
                // slide. Averaging its color error over the background hides it.
                int upperLeft = luma[0], upperRight = luma[columns - 1], lowerLeft = luma[cells - columns];
                int background = Math.Max(Math.Min(upperLeft, upperRight), Math.Min(Math.Max(upperLeft, upperRight), lowerLeft));
                int foreground = 0, strong = 0;
                int[] last = history[Math.Max(0, f - 1) % history.Length];
                bool moving = false;
                ulong subject = 0;
                for (int i = 0; i < cells; i++)
                {
                    int contrast = Math.Abs(luma[i] - background);
                    if (contrast <= 8) continue;
                    if (++foreground > cells / 3) break;
                    subject |= 1UL << i;
                    if (contrast >= 24) strong++;
                    if (Math.Abs(luma[i] - last[i]) >= 5) moving = true;
                }
                if (foreground <= cells / 3)
                {
                    shape.PlainBackground = true;
                    shape.Subject = subject;
                    shape.StrongSubject = strong >= 3;
                    shape.MovingSubject = shape.StrongSubject && moving;
                }
                if (!shape.IsDark) { frames[f] = shape; continue; }
                int[] prev = history[Math.Max(0, f - Rate) % history.Length];
                int exposure = 0;
                if (!edgesOnly)
                {
                    for (int i = 0; i < cells; i++) changes[i] = luma[i] - prev[i];
                    Array.Sort(changes);
                    exposure = changes[cells / 2];
                }
                for (int i = 0; i < cells; i++)
                {
                    ulong bit = 1UL << i;
                    int dx = i % columns == 0 ? 0 : luma[i] - luma[i - 1];
                    int dy = i < columns ? 0 : luma[i] - luma[i - columns];
                    if (dx >= 4) shape.RightLight |= bit;
                    if (dx <= -4) shape.RightDark |= bit;
                    if (dy >= 4) shape.DownLight |= bit;
                    if (dy <= -4) shape.DownDark |= bit;
                    if (edgesOnly) continue;
                    int raw = luma[i] - prev[i];
                    if (Math.Abs(raw) < 2) continue;
                    if (raw - exposure >= 5) shape.Brighter |= bit;
                    if (raw - exposure <= -5) shape.Dimmer |= bit;
                }
                shape.Edges = Bits(shape.RightLight | shape.RightDark) + Bits(shape.DownLight | shape.DownDark);
                shape.Motion = Bits(shape.Brighter | shape.Dimmer);
                frames[f] = shape;
            }
            return frames;
        }

        private static bool DifferentSubjects(DarkFrame a, DarkFrame b)
        {
            // A stationary broadcaster mark over a blank frame is insufficient on
            // its own. Look for a moving subject, or two visibly different subjects.
            return a.PlainBackground && b.PlainBackground && (a.Subject & b.Subject) == 0 &&
                (a.MovingSubject || b.MovingSubject || (a.StrongSubject && b.StrongSubject));
        }

        private static bool SimilarStructure(DarkFrame a, DarkFrame b)
        {
            if (DifferentSubjects(a, b)) return false;
            if (!a.IsDark || !b.IsDark) return true;
            if (Math.Min(a.Edges, b.Edges) < 5) return false;
            int shared = Bits((a.RightLight & b.RightLight) | (a.RightDark & b.RightDark))
                + Bits((a.DownLight & b.DownLight) | (a.DownDark & b.DownDark));
            return 4 * shared >= a.Edges + b.Edges;
        }

        private struct Hit
        {
            public int Video, Frame;
            public Hit(int video, int frame) { Video = video; Frame = frame; }
        }

        // Singletons stay inline. Repeated keys hold consecutive, independently sampled
        // runs by source. Only the last run can change while the batch is being built.
        private struct Bucket
        {
            public Hit First;
            public RepeatedHits Repeated;
        }

        private sealed class RepeatedHits
        {
            public readonly List<Hit> Hits = new List<Hit>(2);
            public int LastVideo, Start, Seen = 1;
        }

        // The callback can inspect the same raw timelines before temporary records are released.
        // In Visual mode it returns the remaining candidates for the full-scene comparison.
        internal delegate IList<VideoItem> ReviewTimelines(Func<VideoItem, byte[]> read);

        public static List<PartialPair> Find(IList<VideoItem> representatives, IProgress<ScanProgress> progress,
            CancellationToken cancel, Action<string> warn, ReviewTimelines review = null, List<PartialPair> fullPairs = null,
            VerifiedFrameCache frames = null)
        {
            return FindMatches(representatives, progress, cancel, warn, false, review, fullPairs, frames ?? new VerifiedFrameCache());
        }

        internal static bool SupportsFullScene(double duration) { return duration >= 4 && duration * Rate <= MaxFrames; }

        internal static List<PartialPair> FindFullScenes(IList<VideoItem> representatives, IProgress<ScanProgress> progress,
            CancellationToken cancel, Action<string> warn, ReviewTimelines review = null)
        {
            return FindMatches(representatives, progress, cancel, warn, true, review, null, null);
        }

        private static List<PartialPair> FindMatches(IList<VideoItem> representatives, IProgress<ScanProgress> progress,
            CancellationToken cancel, Action<string> warn, bool fullLength, ReviewTimelines review, List<PartialPair> fullPairs,
            VerifiedFrameCache frames)
        {
            var matches = new List<PartialPair>();
            cancel.ThrowIfCancellationRequested();
            if (representatives.Count < 2) return matches;
            string decoder = MediaTools.Find("ffmpeg");
            if (decoder == null) { warn("Comparing video timelines requires ffmpeg.exe."); return matches; }
            string stage = fullLength ? "Reading full-length scene timelines" : "Reading partial-match timelines";
            var temp = new Lazy<string>(() =>
            {
                string path = Path.Combine(Path.GetTempPath(), "FrameTwinsTimelines-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(path);
                return path;
            });
            try
            {
                string cache = DataPaths.Folder == null ? null : Path.Combine(DataPaths.Folder, "Timelines-v2");
                try { if (cache != null) Directory.CreateDirectory(cache); }
                catch (Exception ex) { if (!Recoverable(ex)) throw; cache = null; }
                var timelines = new Timeline[representatives.Count];
                var warnings = new string[representatives.Count];
                var acceleration = new TimelineAcceleration();
                var progressGate = new object();
                int done = 0;
                Report(progress, stage, 0, representatives.Count);
                // Claim one timeline per worker at a time. Start expensive decodes early,
                // keeping the original indices for comparisons, ties and warnings.
                var order = Enumerable.Range(0, representatives.Count).OrderByDescending(i =>
                {
                    var video = representatives[i];
                    return video.Duration * Math.Max(1, video.Width) * Math.Max(1, video.Height) *
                        (video.FrameRate > 0 ? video.FrameRate : 30);
                }).ToArray();
                using (var scenes = new SceneVariantMatcher.ScenePipeline(cancel))
                {
                    acceleration.Run(representatives, order, cancel, job =>
                    {
                        int i = job.Index;
                        VideoItem video = representatives[i];
                        try
                        {
                            timelines[i] = ReadTimeline(video, decoder, cache, temp, cancel, acceleration, scenes, job);
                            if (job.Retry) return; // no result or progress until the full software retry finishes
                        }
                        catch (Exception ex)
                        {
                            if (!Recoverable(ex)) throw;
                            warnings[i] = video.Path + (fullLength ? " (full-length scene matching): " : " (partial matching): ") + ex.Message;
                        }
                        if (progress != null)
                            lock (progressGate) Report(progress, stage, ++done, representatives.Count);
                    });
                }
                cancel.ThrowIfCancellationRequested();
                // Both matchers and the warning list receive files in the original scan order.
                foreach (string warning in warnings) if (warning != null) warn(warning);
                var list = timelines.Where(line => line != null).ToList();
                var compared = new HashSet<VideoItem>();
                if (fullLength && review != null) list = ReviewPictures(list, review, warn, compared);
                List<SceneVariantMatcher.Source> sources = null;
                if (list.Count >= 2)
                {
                    if (!fullLength) Compare(list, matches, progress, cancel, warn);
                    sources = list.Where(t => t.File != null).Select(t => new SceneVariantMatcher.Source(t.Video, t.File, t.Frames) {
                        RawVersion = t.RawVersion,
                        DescriptorPath = cache != null && String.Equals(Path.GetDirectoryName(t.File), cache, StringComparison.OrdinalIgnoreCase)
                            ? Path.ChangeExtension(t.File, ".scene") : null
                    }).ToList();
                    if (fullLength) SceneVariantMatcher.AddFullMatches(sources, matches, progress, cancel, warn);
                    else
                    {
                        SceneVariantMatcher.AddMatches(sources, matches, progress, cancel, warn);
                        VerifySourceClips(list, matches, decoder, progress, cancel, warn, frames);
                        PrepareReview(list, matches, cancel, warn);
                    }
                }
                if (!fullLength && review != null)
                {
                    var peers = ReviewPictures(list, review, warn, compared);
                    if (fullPairs != null && peers.Count >= 2 && sources != null)
                    {
                        // Reuse this scan's validated timelines, including temporary records.
                        // Full-scene matching expects eligible peers in duration order.
                        var byVideo = sources.ToDictionary(source => source.Video);
                        var fullSources = peers.Where(p => byVideo.ContainsKey(p.Video)).Select(p => byVideo[p.Video]).ToList();
                        SceneVariantMatcher.AddFullMatches(fullSources, fullPairs, progress, cancel, warn);
                    }
                }
                foreach (var pair in matches) { compared.Add(pair.A); compared.Add(pair.B); }
                if (fullPairs != null)
                    foreach (var pair in fullPairs) { compared.Add(pair.A); compared.Add(pair.B); }
                CheckRepeatedScenes(timelines, compared, decoder, frames, progress, cancel);
                if (cache != null) Trim(cache);
                return matches;
            }
            finally
            {
                if (temp.IsValueCreated)
                {
                    try
                    {
                        foreach (string owned in Directory.EnumerateFiles(temp.Value, "*.timeline")) File.Delete(owned);
                        Directory.Delete(temp.Value, false);
                    }
                    catch (Exception ex) { if (!Recoverable(ex)) throw; }
                }
            }
        }

        private static List<Timeline> ReviewPictures(List<Timeline> list, ReviewTimelines review, Action<string> warn,
            HashSet<VideoItem> compared)
        {
            var byVideo = list.ToDictionary(line => line.Video);
            var peers = review(video =>
            {
                compared.Add(video);
                Timeline line;
                return byVideo.TryGetValue(video, out line) ? Load(line, warn) : null;
            });
            return peers == null ? list : peers.Where(byVideo.ContainsKey).Select(video => byVideo[video]).ToList();
        }

        private static Timeline ReadTimeline(VideoItem video, string decoder, string cache, Lazy<string> temp,
            CancellationToken cancel, TimelineAcceleration acceleration, SceneVariantMatcher.ScenePipeline scenes,
            TimelineAcceleration.Job job)
        {
            cancel.ThrowIfCancellationRequested();
            if (!(video.Duration >= 3)) return null;
            if (video.Duration * Rate > MaxFrames)
                throw new IOException("The timeline exceeds the 24-hour partial-scan limit.");
            using (var held = MediaVersions.HoldFallback(video, cancel))
            {
                if (held == null) Stable(video, cancel);
                string key = cache == null ? null : MediaVersions.FeatureKey(video);
                string path = key == null ? null : Path.Combine(cache, key + ".timeline");
                int frames = 0;
                string rawVersion = job.RequireFullCpu ? null : TimelineProof.Verify(path, FrameBytes, MaxFrames, out frames);
                const int minimumFrames = Rate * 3;
                byte[] data = null;
                if (frames == 0)
                {
                    bool cleanDecode;
                    string shortPath = path == null ? null : Path.ChangeExtension(path, ".short.timeline");
                    if (job.RequireFullCpu)
                    {
                        // Discard the entire failed hardware result. The reference
                        // decoder starts at zero, with no cache or boosted attempt.
                        data = Decode(video, decoder, cancel, out cleanDecode);
                    }
                    else
                    {
                        // Older readers expect every regular .timeline record to have at least
                        // three seconds of video. Keep a verified short result in its own slot.
                        int shortFrames;
                        if (TimelineProof.Verify(shortPath, FrameBytes, minimumFrames - 1, out shortFrames) != null)
                            return null;
                        var old = TryLegacyTimeline(video, decoder, cache, cancel);
                        if (old != null)
                        {
                            scenes.Offer(old.File, old.RawVersion, old.Frames, null);
                            return old;
                        }
                        if (job.Hardware)
                        {
                            data = acceleration.TryDecode(job, video, decoder, cache, cancel);
                            if (data == null) { job.Retry = true; return null; }
                            cleanDecode = true;
                        }
                        else data = acceleration.DecodeSoftware(video, decoder, cancel, out cleanDecode);
                    }
                    if (held == null) Stable(video, cancel);
                    frames = data.Length / FrameBytes;
                    if (frames < minimumFrames)
                    {
                        if (cleanDecode && shortPath != null && Save(shortPath, data)) TimelineProof.Publish(shortPath, data);
                        return null;
                    }
                    if (path != null && Save(path, data)) rawVersion = TimelineProof.Publish(path, data);
                    if (rawVersion == null)
                    {
                        path = Path.Combine(temp.Value, Guid.NewGuid().ToString("N") + ".timeline");
                        File.WriteAllBytes(path, data);
                    }
                }
                scenes.Offer(path, rawVersion, frames, data);
                return new Timeline { Video = video, File = path, Frames = frames, RawVersion = rawVersion };
            }
        }

        private static bool Recoverable(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception
                || ex is NotSupportedException || ex is System.Security.SecurityException;
        }

        private static void Stable(VideoItem video, CancellationToken cancel)
        {
            if (video.MediaVersion != null)
            {
                if (video.MediaVersion != MediaVersions.Current(video))
                    throw new IOException("The video changed after its details were read.");
                return;
            }
            var info = new FileInfo(video.Path);
            if (!info.Exists || info.Length != video.Size || info.LastWriteTimeUtc.Ticks != video.ModifiedUtcTicks ||
                !MediaVersions.FallbackCurrent(video, cancel))
                throw new IOException("The video changed after its details were read.");
        }

        private static bool Save(string path, byte[] bytes)
        {
            string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(staging, bytes);
                if (File.Exists(path)) File.Replace(staging, path, null);
                else File.Move(staging, path);
                return true;
            }
            catch (Exception ex) { if (!Recoverable(ex)) throw; return false; }
            finally { try { File.Delete(staging); } catch (IOException) {} catch (UnauthorizedAccessException) {} }
        }

        private static void Trim(string cache)
        {
            try
            {
                var folder = new DirectoryInfo(cache);
                var timelines = folder.GetFiles("*.timeline");
                var scenes = folder.GetFiles("*.scene");
                var proofs = folder.GetFiles("*.proof");
                var names = scenes.Length == 0 && proofs.Length == 0 ? null :
                    new HashSet<string>(timelines.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
                TrimOld(timelines, TimelineCacheBytes, names);
                foreach (var proof in proofs)
                {
                    string rawName = Path.ChangeExtension(proof.Name, ".timeline");
                    if (!names.Contains(rawName) && !File.Exists(Path.Combine(cache, rawName))) RemoveCacheFile(proof);
                }
                if (scenes.Length == 0) return;
                var retained = new List<FileInfo>(scenes.Length);
                foreach (var side in scenes)
                {
                    string rawName = Path.ChangeExtension(side.Name, ".timeline");
                    if (names.Contains(rawName) || File.Exists(Path.Combine(cache, rawName))) retained.Add(side);
                    else RemoveCacheFile(side);
                }
                TrimOld(retained, DescriptorCacheBytes);
            }
            catch (Exception ex) { if (!Recoverable(ex)) throw; }
        }

        private static void TrimOld(ICollection<FileInfo> files, long byteLimit, HashSet<string> names = null)
        {
            if (files.Count <= TimelineCacheEntries && files.Sum(f => f.Length) <= byteLimit) return;
            long bytes = 0;
            int count = 0;
            // Only change eviction order when already over budget. Leave time for a
            // concurrent publisher to finish writing a timeline's companion proof.
            DateTime grace = DateTime.UtcNow.AddDays(-2);
            foreach (FileInfo f in files.OrderBy(x => names != null && x.LastWriteTimeUtc < grace &&
                !File.Exists(Path.ChangeExtension(x.FullName, ".proof"))).ThenByDescending(x => x.LastWriteTimeUtc))
            {
                bytes += f.Length;
                if (++count > TimelineCacheEntries || bytes > byteLimit)
                {
                    RemoveCacheFile(f);
                    if (names != null) names.Remove(f.Name);
                }
            }
        }

        private static void RemoveCacheFile(FileInfo f)
        {
            try { f.Delete(); }
            catch (Exception ex) { if (!Recoverable(ex)) throw; }
        }

        private static byte[] Decode(VideoItem video, string decoder, CancellationToken cancel, out bool cleanDecode)
        {
            int limit = (int)Math.Min(MaxFrames, Math.Ceiling(video.Duration * Rate) + 4);
            return DecodeFrames(video, decoder, limit, "", "", cancel, out cleanDecode);
        }

        // A minute of 4K120 contains twice as much work as a minute of 4K60.
        // This sets the software time allowance and the hard GPU deadline.
        private static double DecodeBudget(VideoItem video, bool hardware)
        {
            double load = (double)video.Width * video.Height * video.FrameRate / (3840.0 * 2160 * 60);
            if (!(load > 0) || Double.IsInfinity(load)) load = 0;
            return hardware
                ? Math.Min(video.Duration > 3600 ? 7200 : 3600, Math.Max(30, 15 + video.Duration * Math.Max(.65, load)))
                : Math.Min(7200, Math.Max(75, 45 + video.Duration * Math.Max(1, load)));
        }

        private static byte[] DecodeFrames(VideoItem video, string decoder, int limit, string inputOptions,
            string transfer, CancellationToken cancel, out bool cleanDecode, int threads = 2)
        {
            string args = "-nostdin -hide_banner -loglevel error -protocol_whitelist file,pipe " + inputOptions +
                "-threads " + threads.ToString(CultureInfo.InvariantCulture) + " -i \"" + video.Path +
                "\" -map 0:V:0 -an -sn -dn -filter_threads 1 " +
                "-vf setpts=PTS-STARTPTS,fps=4," + transfer + "scale=12:8:flags=area " +
                "-frames:v " + limit.ToString(CultureInfo.InvariantCulture) + " -threads 1 -pix_fmt rgb24 -f rawvideo pipe:1";
            var start = new ProcessStartInfo(decoder, args) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            using (var process = new Process { StartInfo = start })
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                var errors = new StringBuilder();
                bool vp8PacketFailure = false, sawDiagnostic = false;
                process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (errors)
                    {
                        sawDiagnostic = true;
                        if (e.Data.Length == 0) return;
                        if (!vp8PacketFailure) vp8PacketFailure = VideoDecodeErrors.IsVp8PacketFailure(video.Codec, e.Data);
                        if (errors.Length > 0 && errors.Length < 400) errors.Append('\n');
                        int remaining = 400 - errors.Length;
                        errors.Append(e.Data, 0, Math.Min(remaining, e.Data.Length));
                    }
                };
                cancel.ThrowIfCancellationRequested();
                process.Start();
                try
                {
                    using (timeout.Token.Register(delegate { Stop(process); }))
                    using (var raw = new MemoryStream())
                    {
                        bool hardware = inputOptions.Length != 0;
                        var deadline = new DecodeDeadline(DecodeBudget(video, hardware), hardware,
                            limit >= 3 * Rate, video.Duration);
                        var clock = Stopwatch.StartNew();
                        timeout.CancelAfter(TimeSpan.FromSeconds(deadline.Due));
                        process.BeginErrorReadLine();
                        byte[] buffer = new byte[32768];
                        int n;
                        Stream output = process.StandardOutput.BaseStream;
                        while ((n = output.Read(buffer, 0, buffer.Length)) != 0)
                        {
                            if (raw.Length + n > limit * FrameBytes) throw new IOException("Decoded timeline is too large.");
                            long previousFrames = raw.Length / FrameBytes;
                            raw.Write(buffer, 0, n);
                            if (raw.Length / FrameBytes > previousFrames)
                            {
                                double elapsed = clock.Elapsed.TotalSeconds;
                                if (deadline.OnSample(elapsed))
                                    timeout.CancelAfter(TimeSpan.FromSeconds(deadline.Due - elapsed));
                            }
                        }
                        process.WaitForExit();
                        cancel.ThrowIfCancellationRequested();
                        if (timeout.IsCancellationRequested || clock.Elapsed.TotalSeconds >= deadline.Due)
                            throw new IOException("Timed out while reading the video timeline.");
                        if (process.ExitCode != 0 || raw.Length == 0 || raw.Length % FrameBytes != 0)
                        {
                            if (vp8PacketFailure) throw new IOException("FFmpeg could not decode the VP8 packets needed to compare this video's timeline.");
                            throw new IOException(errors.Length == 0 ? "Could not decode the video timeline." : errors.ToString());
                        }
                        lock (errors) cleanDecode = !sawDiagnostic;
                        return raw.ToArray();
                    }
                }
                finally { Stop(process); }
            }
        }

        private static void Stop(Process p)
        {
            try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) {} catch (Win32Exception) {}
        }

        private static void Report(IProgress<ScanProgress> progress, string stage, int done, int total)
        {
            if (progress != null) progress.Report(new ScanProgress { Stage = stage, Done = done, Total = total });
        }

        private static byte[] Load(Timeline line, Action<string> warn)
        {
            return Load(line, 0, line.Frames, warn);
        }

        private static byte[] Load(Timeline line, int first, int count, Action<string> warn)
        {
            // Pair workers can share a timeline. Keep the validity check, read and
            // invalidation on failure together so another worker never opens null.
            lock (line) return LoadLocked(line, first, count, warn);
        }

        private static byte[] LoadLocked(Timeline line, int first, int count, Action<string> warn)
        {
            if (line.File == null) return null;
            // A reusable buffer is valid only while the same input remains pinned
            // or after revalidating the exact timeline version on an open handle.
            byte[] retained = line.Memo != null && first == 0 && count == line.Frames ? line.Memo.Pixels : null;
            try
            {
                if (line.PinnedRaw != null)
                {
                    if (retained != null) return retained;
                    // PinInputs validated this exact handle and holds it against writes.
                    lock (line.PinnedRaw)
                    {
                        line.PinnedRaw.Position = (long)first * FrameBytes;
                        return ReadRaw(line.PinnedRaw, count * FrameBytes);
                    }
                }
                using (var input = File.Open(line.File, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (input.Length != (long)line.Frames * FrameBytes ||
                        (line.RawVersion != null && MediaVersions.StreamVersion(input) != line.RawVersion))
                        throw new IOException("Timeline cache changed during the scan.");
                    if (retained != null && line.RawVersion != null) return retained;
                    input.Position = (long)first * FrameBytes;
                    return ReadRaw(input, count * FrameBytes);
                }
            }
            catch (Exception ex)
            {
                if (!Recoverable(ex)) throw;
                line.File = null;
                warn(line.Video.Path + " (partial matching): " + ex.Message);
                return null;
            }
        }

        private static byte[] ReadRaw(FileStream input, int length)
        {
            var result = new byte[length];
            for (int offset = 0; offset < length; )
            {
                int read = input.Read(result, offset, length - offset);
                if (read == 0) throw new EndOfStreamException("Incomplete timeline cache entry.");
                offset += read;
            }
            return result;
        }

        // Index one bounded batch and query every later file against it. Each file pair belongs to
        // exactly one batch. No matrix of frame combinations or all-file set of decoded RGB data.
        private static void Compare(List<Timeline> lines, List<PartialPair> matches, IProgress<ScanProgress> progress,
            CancellationToken cancel, Action<string> warn)
        {
            using (var reuse = StrictComparisonReuse.Open(lines, cancel))
            {
                bool clean = true;
                try
                {
                    CompareBatches(lines, matches, progress, cancel, message => { clean = false; warn(message); }, reuse);
                }
                finally
                {
                    foreach (var line in lines) { line.Memo = null; line.Data = null; line.Dark = null; }
                }
                VerifyDisplacedScenes(lines, matches, cancel, warn);
                cancel.ThrowIfCancellationRequested();
                if (clean && reuse != null) reuse.Commit();
            }
        }

        // Some edits start with their main scene. A third file can establish that the
        // same passage is interior, and a fourth that it closes the file. A standalone
        // excerpt or a single compilation cannot vouch for a pair of common intros.
        private sealed class Placement
        {
            public int Source, Witness;
            public double Start, OtherStart, Seconds;
        }

        private const int MaxPlacements = 32;
        private static void TrackPlacement(List<Placement>[] groups, int key, Placement placement)
        {
            // A title appearing in many files is ambiguous. Keep a bounded set per file,
            // and leave overloaded groups out of this optional corroboration.
            var list = groups[key] ?? (groups[key] = new List<Placement>());
            if (list.Count <= MaxPlacements) list.Add(placement);
        }

        private static bool CoversEnding(Placement e, double start, double length, List<Timeline> lines)
        {
            double duration = lines[e.Witness].Video.Duration;
            return e.Start <= start + .5 && e.Start + e.Seconds >= start + length - .5 &&
                length >= duration * .5 && duration - (e.OtherStart + start - e.Start + length) <= 2;
        }

        private static void VerifyDisplacedScenes(List<Timeline> lines, List<PartialPair> matches, CancellationToken cancel, Action<string> warn)
        {
            if (lines.Count < 4 || matches.Count < 4) return;
            var positions = new Dictionary<VideoItem,int>();
            for (int i = 0; i < lines.Count; i++) positions.Add(lines[i].Video, i);
            var middles = new List<Placement>[lines.Count];
            var endings = new List<Placement>[lines.Count];
            foreach (var pair in matches)
            {
                cancel.ThrowIfCancellationRequested();
                // Both edits must be primarily composed of this actual matched scene.
                if (pair.Seconds < PartialEdgeMatches.LongBumper || pair.Seconds < Math.Max(pair.A.Duration, pair.B.Duration) * .5) continue;
                bool left = pair.StartA <= 2;
                VideoItem source = left ? pair.A : pair.B, witness = left ? pair.B : pair.A;
                double start = left ? pair.StartA : pair.StartB, other = left ? pair.StartB : pair.StartA;
                if (start > 2 || other < 4) continue;
                double tail = witness.Duration - other - pair.Seconds;
                var placement = new Placement { Source = positions[source], Witness = positions[witness],
                    Start = start, OtherStart = other, Seconds = pair.Seconds };
                // Intersect the two placements later: only one placement may include
                // an additional title following the common scene.
                if (witness.Duration - other >= PartialEdgeMatches.LongBumper + 4) TrackPlacement(middles, placement.Witness, placement);
                if (tail <= 2) TrackPlacement(endings, placement.Source, placement);
            }
            // MaxPlacements bounds the work per witness. A library-wide cutoff
            // here would discard confirmed placements when unrelated files go away.
            var candidates = new Dictionary<long, PartialPair>();
            foreach (var group in middles)
            {
                if (group == null || group.Count > MaxPlacements) continue;
                for (int i = 0; i < group.Count; i++)
                for (int j = i + 1; j < group.Count; j++)
                {
                    cancel.ThrowIfCancellationRequested();
                    var x = group[i]; var y = group[j];
                    if (x.Source > y.Source) { var swap = x; x = y; y = swap; }
                    if (Math.Abs(x.OtherStart - y.OtherStart) > .5 || lines[x.Source].Frames + lines[y.Source].Frames > BatchFrames) continue;
                    long key = ((long)x.Source << 32) | (uint)y.Source;
                    if (candidates.ContainsKey(key)) continue;
                    var endsX = endings[x.Source]; var endsY = endings[y.Source];
                    if (endsX == null || endsY == null || endsX.Count > MaxPlacements || endsY.Count > MaxPlacements) continue;
                    double from = Math.Max(x.OtherStart, y.OtherStart);
                    double length = Math.Min(x.OtherStart + x.Seconds, y.OtherStart + y.Seconds) - from;
                    double startX = x.Start + from - x.OtherStart, startY = y.Start + from - y.OtherStart;
                    double durationX = lines[x.Source].Video.Duration, durationY = lines[y.Source].Video.Duration;
                    double durationW = lines[x.Witness].Video.Duration;
                    if (length < PartialEdgeMatches.LongBumper || length < .5 * Math.Max(durationW, Math.Max(durationX, durationY)) ||
                        durationW - from - length < 4 || Math.Min(durationX - startX, durationY - startY) - length < 2) continue;
                    bool confirmed = endsX.Any(ex => ex.Witness != x.Witness && ex.Witness != y.Source &&
                        CoversEnding(ex, startX, length, lines) && endsY.Any(ey => ey.Witness == ex.Witness &&
                            CoversEnding(ey, startY, length, lines) &&
                            Math.Abs((ex.OtherStart + startX - ex.Start) - (ey.OtherStart + startY - ey.Start)) <= .5));
                    if (!confirmed) continue;
                    candidates.Add(key, new PartialPair { A = lines[x.Source].Video, B = lines[y.Source].Video,
                        StartA = startX, StartB = startY, Seconds = length });
                }
            }
            if (candidates.Count == 0) return;
            foreach (var pair in matches)
            {
                int a = positions[pair.A], b = positions[pair.B];
                candidates.Remove(((long)Math.Min(a,b) << 32) | (uint)Math.Max(a,b));
            }
            var resident = new Dictionary<int, Timeline>();
            int frames = 0;
            foreach (var entry in candidates.OrderBy(kv => kv.Key))
            {
                cancel.ThrowIfCancellationRequested();
                int a = (int)(entry.Key >> 32), b = (int)entry.Key;
                if (frames + (resident.ContainsKey(a) ? 0 : lines[a].Frames) +
                    (resident.ContainsKey(b) ? 0 : lines[b].Frames) > BatchFrames)
                { resident.Clear(); frames = 0; }
                foreach (int index in new[]{a, b})
                {
                    if (resident.ContainsKey(index)) continue;
                    var line = lines[index];
                    var bytes = Load(line, warn);
                    resident.Add(index, bytes == null ? null : new Timeline { Video = line.Video, Data = bytes,
                        Dark = DarkFrames(bytes, cancel), Motion = line.Motion, Frames = line.Frames });
                    frames += line.Frames;
                }
                if (resident[a] == null || resident[b] == null) continue;
                var found = VerifyPlacement(resident[a], resident[b], entry.Value, cancel);
                if (found != null) matches.Add(found);
            }
        }

        private static PartialPair VerifyPlacement(Timeline a, Timeline b, PartialPair claim, CancellationToken cancel)
        {
            // Verify the two files directly at the witnessed alignment. Bound verification
            // to the witnessed interval; a longer common title cannot inherit its proof.
            int first = (int)Math.Round(claim.StartB * Rate), delta = (int)Math.Round((claim.StartA - claim.StartB) * Rate);
            int end = Math.Min(Math.Min(b.Frames, a.Frames - delta), (int)Math.Round((claim.StartB + claim.Seconds) * Rate));
            int minFrames = (int)Math.Ceiling(claim.Seconds * Rate) - 2;
            if (first < 0 || first + delta < 0 || end - first < minFrames) return null;
            for (int seed = first; seed < end; seed++)
            {
                if ((seed & 127) == 0) cancel.ThrowIfCancellationRequested();
                if (!Anchor(b.Data, b.Dark, seed, b.Frames) || !SimilarStructure(a.Dark[seed + delta], b.Dark[seed]) ||
                    Difference(a.Data, seed + delta, b.Data, seed, FrameBytes * 12) > FrameBytes * 12) continue;
                int until;
                var found = Verify(a, b, b.Data, b.Dark, seed, delta, first, end, minFrames, cancel, out until);
                if (found != null) return found;
                seed = until;
            }
            return null;
        }

        private static void CompareBatches(List<Timeline> lines, List<PartialPair> matches, IProgress<ScanProgress> progress,
            CancellationToken cancel, Action<string> warn, StrictComparisonReuse reuse)
        {
            int batch = 0;
            long reserved = -1;
            while (batch < lines.Count - 1)
            {
                int end = batch, frames = 0;
                while (end < lines.Count - 1 && (end == batch || frames + lines[end].Frames <= BatchFrames))
                    frames += lines[end++].Frames;
                int mark = matches.Count, firstQuery = batch + 1;
                PreparedIndex prepared = null;
                if (reuse != null) prepared = reuse.Replay(batch, end, lines, matches, cancel, ref firstQuery);
                Dictionary<uint, Bucket> index = null;
                if (firstQuery < lines.Count)
                {
                    if (reserved < 0) reserved = QueryMemo.Plan(lines, Math.Max(firstQuery, end), cancel);
                    else if (reserved > 0 && !QueryMemo.HasRoom())
                    {
                        for (int i = batch; i < lines.Count; i++) lines[i].Memo = null;
                        reserved = 0;
                    }
                    if (prepared != null) index = prepared.Restore(batch, lines);
                    else
                    {
                        index = new Dictionary<uint, Bucket>();
                        for (int i = batch; i < end; i++)
                        {
                            cancel.ThrowIfCancellationRequested();
                            var line = lines[i];
                            line.Data = Load(line, warn);
                            if (line.Data != null)
                            {
                                line.Dark = (line.Memo == null ? null : line.Memo.Shapes) ?? DarkFrames(line.Data, cancel);
                                Index(index, line, i, cancel);
                            }
                        }
                    }
                    CompareQueries(index, lines, batch, firstQuery, matches, progress, cancel, warn);
                }
                if (reuse != null) reuse.Save(batch, end, lines, index, prepared, matches, mark);
                for (int i = batch; i < end; i++) { lines[i].Data = null; lines[i].Dark = null; lines[i].Memo = null; }
                batch = end;
            }
        }

        private static void CompareQueries(Dictionary<uint, Bucket> index, List<Timeline> lines, int batch, int firstQuery,
            List<PartialPair> matches, IProgress<ScanProgress> progress, CancellationToken cancel, Action<string> warn)
        {
            string stage = "Comparing partial matches (batch starting at " + (batch + 1) + ")";
            var options = new ParallelOptions { CancellationToken = cancel };
            var progressGate = new object();
            for (int first = firstQuery; first < lines.Count; )
            {
                cancel.ThrowIfCancellationRequested();
                int workers = QueryCapacity(lines[first]);
                int end = first + 1;
                while (workers > 1 && end < lines.Count && end - first < QueryBlockSize &&
                    QueryCapacity(lines[end]) == workers) end++;
                if (end == first + 1)
                {
                    Report(progress, stage, first + 1, lines.Count);
                    ReadAndQuery(index, lines, first, matches, cancel, warn);
                    first++;
                    continue;
                }
                var found = new List<PartialPair>[end - first];
                var warnings = new string[end - first];
                int done = first;
                options.MaxDegreeOfParallelism = workers;
                Parallel.For(first, end, options, i =>
                {
                    int slot = i - first;
                    var pairs = new List<PartialPair>();
                    ReadAndQuery(index, lines, i, pairs, cancel, message => warnings[slot] = message);
                    if (pairs.Count != 0) found[slot] = pairs;
                    if (progress != null) lock (progressGate) Report(progress, stage, ++done, lines.Count);
                });
                // Index and query order decide ties and determine the review order.
                for (int slot = 0; slot < found.Length; slot++)
                {
                    if (warnings[slot] != null) warn(warnings[slot]);
                    if (found[slot] != null) matches.AddRange(found[slot]);
                }
                first = end;
            }
        }

        private static int QueryCapacity(Timeline line)
        {
            // Indexed files share their RGB and dark frames. For fresh loads keep the total live
            // frames within one batch, or read one oversize timeline by itself.
            return line.Data != null ? QueryWorkers : Math.Max(1, Math.Min(QueryWorkers, BatchFrames / line.Frames));
        }

        private static void ReadAndQuery(Dictionary<uint, Bucket> index, List<Timeline> lines, int i,
            List<PartialPair> matches, CancellationToken cancel, Action<string> warn)
        {
            var query = lines[i];
            byte[] bytes = query.Data ?? Load(query, warn);
            if (bytes == null) return;
            var memo = query.Memo;
            var dark = query.Dark ?? (memo == null ? null : memo.Shapes) ?? DarkFrames(bytes, cancel);
            if (memo != null && memo.Shapes == null) memo.Remember(bytes, dark, cancel);
            Query(index, lines, i, bytes, dark, matches, cancel);
        }

        private static int[][] BuildBands()
        {
            // Each band samples six color channels spread across the image, avoiding outer black bars.
            var bands = new int[6][];
            var rng = new Random(1729);
            for (int b = 0; b < bands.Length; b++)
            {
                bands[b] = new int[6];
                for (int k = 0; k < bands[b].Length; k++)
                    bands[b][k] = (rng.Next(1, Height - 1) * Width + rng.Next(1, Width - 1)) * 3 + rng.Next(3);
            }
            return bands;
        }

        private static uint Key(byte[] data, int start, int band)
        {
            uint value = (uint)band;
            foreach (int channel in Bands[band])
                value = (value << 4) | (uint)(data[start + channel] >> 4);
            return value;
        }

        private static bool Detailed(byte[] data, int pos)
        {
            int variance = 0;
            for (int j = 0; j < FrameBytes; j += 3)
            {
                variance += PixelMath.AbsDifference(data[pos + j] - data[pos]) + PixelMath.AbsDifference(data[pos + j + 1] - data[pos + 1])
                    + PixelMath.AbsDifference(data[pos + j + 2] - data[pos + 2]);
                if (variance > FrameBytes * 7) return true;
            }
            return false;
        }

        private static bool HasDetail(byte[] data, DarkFrame[] shapes, int frame)
        {
            return shapes[frame].IsDark ? shapes[frame].Edges >= 5 : Detailed(data, frame * FrameBytes);
        }

        private static MotionSamples MovingDetail(Timeline line, byte[] data, DarkFrame[] shapes, CancellationToken cancel)
        {
            lock (line)
            {
                if (line.Motion != null) return line.Motion;
                var motion = new MotionSamples(line.Frames);
                for (int f = Rate; f < line.Frames; f++)
                {
                    if ((f & 255) == 0) cancel.ThrowIfCancellationRequested();
                    if (!HasDetail(data, shapes, f)) continue;
                    bool moving = shapes[f].IsDark ? shapes[f].Motion >= 2 :
                        Difference(data, f, data, f - Rate, FrameBytes) >= FrameBytes;
                    if (moving) motion.Words[f >> 6] |= 1UL << (f & 63);
                }
                line.Motion = motion;
                return motion;
            }
        }

        private static void Index(Dictionary<uint, Bucket> index, Timeline line, int video, CancellationToken cancel)
        {
            int stride = Math.Max(1, (line.Frames + BatchFrames - 1) / BatchFrames);
            for (int frame = 0; frame < line.Frames; frame += stride)
            {
                if ((frame % 128) < stride) cancel.ThrowIfCancellationRequested();
                int pos = frame * FrameBytes;
                uint order = line.Dark[frame].PictureOrder;
                if (order != 0 && (frame / stride) % Rate == 0)
                    for (int band = 0; band < 2; band++)
                        AddHit(index, GradedKey(order, band), video, frame, true);
                if (!Anchor(line.Data, line.Dark, frame, line.Frames)) continue;
                for (int b = 0; b < Bands.Length; b++)
                    AddHit(index, Key(line.Data, pos, b), video, frame, false);
            }
        }

        private static void AddHit(Dictionary<uint, Bucket> index, uint key, int video, int frame, bool graded)
        {
            Bucket bucket;
            if (!index.TryGetValue(key, out bucket))
            {
                index.Add(key, new Bucket { First = new Hit(video, frame) });
                return;
            }
            if (bucket.Repeated == null)
            {
                bucket.Repeated = new RepeatedHits { LastVideo = bucket.First.Video };
                bucket.Repeated.Hits.Add(bucket.First);
                index[key] = bucket;
            }
            var repeated = bucket.Repeated;
            if (repeated.LastVideo != video)
            {
                repeated.LastVideo = video;
                repeated.Start = repeated.Hits.Count;
                repeated.Seen = 0;
            }
            int seen = ++repeated.Seen;
            if (graded && seen > 192)
            {
                // An uninformative colour-order key in one source must not
                // suppress evidence for that key in any other source.
                if (seen == 193) repeated.Hits.RemoveRange(repeated.Start, MaxBucket);
                return;
            }
            if (seen <= MaxBucket) repeated.Hits.Add(new Hit(video, frame));
            else
            {
                // Deterministic reservoir draw using only the key and occurrence
                // within this source, independent of file number and batch.
                uint draw = unchecked(key + 0x9e3779b9u * (uint)seen);
                draw = unchecked((draw ^ (draw >> 16)) * 0x85ebca6bu);
                draw = unchecked((draw ^ (draw >> 13)) * 0xc2b2ae35u);
                int replacement = (int)(((ulong)(draw ^ (draw >> 16)) * (uint)seen) >> 32);
                if (replacement < MaxBucket) repeated.Hits[repeated.Start + replacement] = new Hit(video, frame);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static int Difference(byte[] a, int f, byte[] b, int g, int cutoff)
        {
            // A rejected score is used only as > cutoff. SIMD computes the
            // whole sum, preserving the exact score for every accepted frame.
            if (MatchScores.Enabled && (uint)f < (uint)(a.Length / FrameBytes) &&
                (uint)g < (uint)(b.Length / FrameBytes))
                return MatchScores.Difference(ref a[f * FrameBytes], ref b[g * FrameBytes], cutoff);
            return ManagedDifference(a, f, b, g, cutoff);
        }

        private static int ManagedDifference(byte[] a, int f, byte[] b, int g, int cutoff)
        {
            int sum = 0, ai = f * FrameBytes, bi = g * FrameBytes;
            for (int j = 0; j < FrameBytes; j += 3)
            {
                sum += PixelMath.AbsDifference(a[ai + j] - b[bi + j]) + PixelMath.AbsDifference(a[ai + j + 1] - b[bi + j + 1])
                    + PixelMath.AbsDifference(a[ai + j + 2] - b[bi + j + 2]);
                if (sum > cutoff) break;
            }
            return sum;
        }

        internal sealed class VisualTimeline
        {
            internal readonly byte[] Pixels;
            private DarkFrame[] shapes;
            private readonly CancellationToken cancel;
            internal VisualTimeline(byte[] pixels, CancellationToken cancel)
            {
                Pixels = pixels;
                this.cancel = cancel;
            }

            private DarkFrame Shape(int index)
            {
                if (shapes == null) shapes = DarkFrames(Pixels, cancel, true);
                return shapes[index];
            }

            internal bool FrameAgrees(int a, VisualTimeline other, int b)
            {
                const int maxError = FrameBytes * 25;
                int error = Difference(Pixels, a, other.Pixels, b, maxError);
                if (error == 0) return true;
                if (error > maxError) return false;
                DarkFrame x = Shape(a), y = other.Shape(b);
                if (x.Edges >= 5 && y.Edges >= 5) return SimilarStructure(x, y);
                return !DifferentSubjects(x, y);
            }
        }

        internal static bool ConsistentVisualTimelines(VisualTimeline left, VisualTimeline right, CancellationToken cancel)
        {
            // Five visual samples already agreed. Look for a sustained contradiction
            // between them, allowing a quarter-second of frame/seek rounding.
            int frames = left.Pixels.Length / FrameBytes, others = right.Pixels.Length / FrameBytes;
            int count = Math.Min(frames, others), missesA = 0, missesB = 0;
            if (count < Rate) return false;
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                int a = (int)Math.Round(i * (frames - 1.0) / (count - 1));
                int b = (int)Math.Round(i * (others - 1.0) / (count - 1));
                if (left.FrameAgrees(a, right, b)) { missesA = missesB = 0; continue; }
                bool nearbyA = (a > 0 && left.FrameAgrees(a - 1, right, b)) ||
                    (a + 1 < frames && left.FrameAgrees(a + 1, right, b));
                bool nearbyB = (b > 0 && left.FrameAgrees(a, right, b - 1)) ||
                    (b + 1 < others && left.FrameAgrees(a, right, b + 1));
                missesA = nearbyA ? 0 : missesA + 1;
                missesB = nearbyB ? 0 : missesB + 1;
                if (missesA >= Rate || missesB >= Rate) return false;
            }
            return true;
        }

        private static bool Anchor(byte[] data, DarkFrame[] dark, int frame, int frames)
        {
            if (dark[frame].IsDark)
                return dark[frame].Edges >= 5 && (dark[frame].Motion >= 3 ||
                    (frame + Rate < frames && dark[frame + Rate].Motion >= 3));
            if (!Detailed(data, frame * FrameBytes)) return false;
            int before = Math.Max(0, frame - Rate), after = Math.Min(frames - 1, frame + Rate);
            return Difference(data, frame, data, before, FrameBytes) > FrameBytes ||
                Difference(data, frame, data, after, FrameBytes) > FrameBytes;
        }

        private static void Query(Dictionary<uint, Bucket> index, List<Timeline> lines, int queryIndex, byte[] bytes,
            DarkFrame[] queryDark, List<PartialPair> matches, CancellationToken cancel)
        {
            var edges = new Dictionary<int, PartialEdgeMatches>();
            var best = QueryMatches(index, lines, queryIndex, bytes, queryDark, edges, false, cancel);
            Dictionary<int, PartialEdgeMatches> retry = null;
            foreach (var entry in edges)
            {
                cancel.ThrowIfCancellationRequested();
                PartialPair winner;
                best.TryGetValue(entry.Key, out winner);
                Timeline prior = lines[entry.Key];
                entry.Value.CompleteOpenings(winner != null ? new[] { winner } : Enumerable.Empty<PartialPair>(),
                    p => PartialEdgeMatches.DifferentFollowingFootage(p,
                        (x,y) => DifferentFrame(prior.Data, prior.Dark, bytes, queryDark, x, y)));
                if (winner != null && entry.Value.Suppresses(winner))
                {
                    // A later alignment established a longer opening. The old winner
                    // may already have pruned a valid shorter scene. Recheck just these
                    // pairs against the final boundaries using the already loaded frames.
                    if (retry == null) retry = new Dictionary<int, PartialEdgeMatches>();
                    retry.Add(entry.Key, entry.Value);
                    best.Remove(entry.Key);
                }
                else
                {
                    foreach (var candidate in entry.Value.EligibleNearEdges()) KeepBest(best, entry.Key, candidate);
                }
            }
            if (retry != null)
                foreach (var entry in QueryMatches(index, lines, queryIndex, bytes, queryDark, retry, true, cancel))
                    best.Add(entry.Key, entry.Value);
            FindGradedScenes(index, lines, queryIndex, bytes, queryDark, edges, best, cancel);
            matches.AddRange(best.OrderBy(item => item.Key).Select(item => item.Value));
        }

        private static Dictionary<int, PartialPair> QueryMatches(Dictionary<uint, Bucket> index, List<Timeline> lines,
            int queryIndex, byte[] bytes, DarkFrame[] queryDark, Dictionary<int, PartialEdgeMatches> edges,
            bool finalBoundaries, CancellationToken cancel)
        {
            var best = new Dictionary<int, PartialPair>();
            var covered = new Dictionary<long, int>();
            var visited = new HashSet<long>();
            Timeline query = lines[queryIndex];
            uint[] keys = query.Memo == null ? null : query.Memo.Keys;
            for (int q = 0; q < query.Frames; q++)
            {
                cancel.ThrowIfCancellationRequested();
                int pos = q * FrameBytes;
                if (keys == null ? !Anchor(bytes, queryDark, q, query.Frames) : keys[q * Bands.Length] == UInt32.MaxValue) continue;
                visited.Clear();
                for (int b = 0; b < Bands.Length; b++)
                {
                    Bucket bucket;
                    uint key = keys == null ? Key(bytes, pos, b) : keys[q * Bands.Length + b];
                    if (!index.TryGetValue(key, out bucket)) continue;
                    int count = bucket.Repeated == null ? 1 : bucket.Repeated.Hits.Count;
                    for (int h = 0; h < count; h++)
                    {
                        Hit hit = bucket.Repeated == null ? bucket.First : bucket.Repeated.Hits[h];
                        if (hit.Video >= queryIndex) break;
                        if (finalBoundaries && !edges.ContainsKey(hit.Video)) continue;
                        int delta = hit.Frame - q;
                        long diagonal = ((long)hit.Video << 32) | (uint)delta;
                        int until;
                        if (!visited.Add(diagonal) || (covered.TryGetValue(diagonal, out until) && until >= q)) continue;
                        Timeline prior = lines[hit.Video];
                        int minFrames = Rate * (Math.Min(prior.Video.Duration, query.Video.Duration) <= 30 ? 3 : 6);
                        int lo = Math.Max(0, -delta), hi = Math.Min(query.Frames, prior.Frames - delta);
                        PartialPair previous;
                        best.TryGetValue(hit.Video, out previous);
                        if (hi - lo < minFrames) continue;
                        if (previous != null)
                        {
                            double limit = (hi - lo) / (double)Rate;
                            int priorDelta = (int)Math.Round((previous.StartA - previous.StartB) * Rate);
                            if (limit < previous.Seconds || (limit == previous.Seconds &&
                                (previous.MeanError == 0 || Math.Abs(priorDelta - delta) > 2))) continue;
                        }
                        if (Difference(prior.Data, hit.Frame, bytes, q, FrameBytes * 12) > FrameBytes * 12) continue;
                        if (!SimilarStructure(prior.Dark[hit.Frame], queryDark[q])) continue;
                        var found = Verify(prior, query, bytes, queryDark, q, delta, lo, hi, minFrames, cancel, out until);
                        if (covered.Count > 96000) covered.Clear();
                        covered[diagonal] = until;
                        if (found == null) continue;
                        PartialEdgeMatches edge;
                        if (!edges.TryGetValue(hit.Video, out edge)) edges.Add(hit.Video, edge = new PartialEdgeMatches());
                        if (finalBoundaries ? !edge.Suppresses(found) : edge.Consider(found))
                            KeepBest(best, hit.Video, found);
                    }
                }
            }
            return best;
        }

        private static void KeepBest(Dictionary<int, PartialPair> best, int key, PartialPair candidate)
        {
            PartialPair prior;
            if (!best.TryGetValue(key, out prior) || candidate.Seconds > prior.Seconds ||
                (candidate.Seconds == prior.Seconds && candidate.MeanError < prior.MeanError)) best[key] = candidate;
        }

        private static PartialPair Verify(Timeline prior, Timeline query, byte[] data, DarkFrame[] queryDark, int seed, int delta,
            int lo, int hi, int minFrames, CancellationToken cancel, out int until)
        {
            int first = seed, last = seed;
            // Permit a single mismatched sample at a scene boundary under fractional-frame alignment.
            for (int direction = -1; direction <= 1; direction += 2)
            {
                int misses = 0;
                for (int q = seed + direction; q >= lo && q < hi; q += direction)
                {
                    if ((q & 127) == 0) cancel.ThrowIfCancellationRequested();
                    if (!SimilarStructure(prior.Dark[q + delta], queryDark[q]) ||
                        Difference(prior.Data, q + delta, data, q, FrameBytes * 17) > FrameBytes * 17)
                    {
                        if (++misses >= 2) break;
                        continue;
                    }
                    misses = 0;
                    if (direction < 0) first = q; else last = q;
                }
            }
            until = last;
            while (first < last && !HasDetail(data, queryDark, first)) first++;
            while (last > first && !HasDetail(data, queryDark, last)) last--;
            int length = last - first + 1;
            if (length < minFrames) return null;
            int good = 0;
            long errors = 0, motionA = 0, motionB = 0, motionMismatch = 0;
            int movingFrames = 0;
            int darkSamples = 0, darkMoving = 0, sharedMotion = 0, darkMotion = 0;
            for (int q = first; q <= last; q++)
            {
                if ((q & 127) == 0) cancel.ThrowIfCancellationRequested();
                int raw = Difference(prior.Data, q + delta, data, q, FrameBytes * 255);
                errors += raw;
                if (raw <= FrameBytes * 14) good++;
                if (q < first + Rate) continue;
                DarkFrame da = prior.Dark[q + delta], db = queryDark[q];
                if (da.IsDark && db.IsDark)
                {
                    darkSamples++;
                    int same = Bits((da.Brighter & db.Brighter) | (da.Dimmer & db.Dimmer));
                    if (same >= 2) darkMoving++;
                    sharedMotion += same;
                    darkMotion += da.Motion + db.Motion;
                }
                int a = (q + delta) * FrameBytes, b = q * FrameBytes, prev = Rate * FrameBytes;
                int ma = 0, mb = 0, mismatch = 0;
                // Both pointers need a complete current frame and the frame
                // exactly one second earlier in the same pinned buffer.
                if (MatchScores.Enabled && q + delta >= Rate && q >= Rate &&
                    q + delta < prior.Data.Length / FrameBytes && q < data.Length / FrameBytes)
                {
                    MatchScores.MotionTotals totals;
                    MatchScores.Motion(ref prior.Data[a], ref data[b], out totals);
                    ma = totals.A; mb = totals.B; mismatch = totals.Mismatch;
                }
                else
                {
                    for (int j = 0; j < FrameBytes; j++)
                    {
                        int changeA = prior.Data[a + j] - prior.Data[a + j - prev];
                        int changeB = data[b + j] - data[b + j - prev];
                        ma += PixelMath.AbsDifference(changeA);
                        mb += PixelMath.AbsDifference(changeB);
                        mismatch += PixelMath.AbsDifference(changeA - changeB);
                    }
                }
                motionA += ma; motionB += mb; motionMismatch += mismatch;
                if (Math.Min(ma, mb) >= FrameBytes) movingFrames++;
            }
            // Both sequences must actually change and their changes must agree. This rejects long
            // static titles and similar-looking backgrounds carrying unrelated foreground motion.
            if (good < length * .80 || errors > (long)FrameBytes * length * 11 ||
                motionMismatch > .70 * (motionA + motionB)) return null;
            if (2 * darkSamples >= length - Rate)
            {
                if (darkMoving < Math.Max(2, darkSamples / 5) || 4 * sharedMotion < darkMotion) return null;
            }
            else if (movingFrames < 2 || Math.Min(motionA, motionB) < (length - Rate) * (long)FrameBytes) return null;
            double startA = (first + delta) / (double)Rate, startB = first / (double)Rate;
            double seconds = Math.Min(length / (double)Rate, Math.Min(prior.Video.Duration - startA, query.Video.Duration - startB));
            if (seconds < minFrames / (double)Rate - .04) return null;
            int previewFrame = BestPreview(prior, data, queryDark, first, last, delta);
            // FFmpeg fps rounds source timestamps to the nearest grid point; the emitted frame
            // typically lies just before the middle of that sample bin.
            double preview = (previewFrame - first + .43) / Rate;
            var match = new PartialPair { A = prior.Video, B = query.Video, StartA = startA, StartB = startB,
                Seconds = seconds, PreviewOffset = Math.Min(seconds - .01, preview), MeanError = errors / ((double)length * FrameBytes),
                MotionA = MovingDetail(prior, prior.Data, prior.Dark, cancel), MotionB = MovingDetail(query, data, queryDark, cancel) };
            if (PartialEdgeMatches.NeedsBodyEvidence(match)) CheckDifferentBody(match, prior.Data, prior.Dark, data, queryDark);
            if (PartialEdgeMatches.FollowsLeadingCards(match)) CheckFadedTitle(match, prior.Data, prior.Dark, data, queryDark);
            if (PartialEdgeMatches.MayBeClosing(match, prior.Frames, query.Frames))
                CheckClosingPictures(match, prior.Data, data);
            return match;
        }

        private static void CheckClosingPictures(PartialPair p, byte[] a, byte[] b)
        {
            int endA = PictureEnd(p.MotionA, a), endB = PictureEnd(p.MotionB, b);
            PartialEdgeMatches.CheckClosing(p, endA, endB, (x,y) => SameGradedPicture(a, x, b, y));
        }

        private static int PictureEnd(MotionSamples motion, byte[] pixels)
        {
            return motion.EndingHold(f => {
                int offset = f * FrameBytes;
                for (int i = offset; i < offset + FrameBytes; i++) if (pixels[i] > 18) return false;
                return true;
            }, (a,b) => Difference(pixels, a, pixels, b, 3 * FrameBytes) <= 3 * FrameBytes);
        }

        private static bool SameGradedPicture(byte[] a, int x, byte[] b, int y)
        {
            if (Difference(a, x, b, y, 16 * FrameBytes) <= 16 * FrameBytes) return true;
            // Correlation of the small luma images tolerates a change in exposure
            // while requiring the same light and dark shapes across the screen.
            int ax = x * FrameBytes, by = y * FrameBytes;
            int sumA = 0, sumB = 0, aa = 0, bb = 0, ab = 0;
            const int cells = Width * Height;
            for (int i = 0; i < FrameBytes; i += 3)
            {
                int left = (a[ax+i] + 2*a[ax+i+1] + a[ax+i+2]) >> 2;
                int right = (b[by+i] + 2*b[by+i+1] + b[by+i+2]) >> 2;
                sumA += left; sumB += right;
                aa += left*left; bb += right*right; ab += left*right;
            }
            double varA = cells*aa - sumA*sumA, varB = cells*bb - sumB*sumB;
            double covariance = cells*ab - sumA*sumB;
            return covariance > 0 && Math.Min(varA,varB) >= 16 * cells * cells &&
                covariance * covariance >= .82 * varA * varB;
        }

        private static void CheckFadedTitle(PartialPair match, byte[] a, DarkFrame[] darkA, byte[] b, DarkFrame[] darkB)
        {
            PartialEdgeMatches.CheckSharedSlate(match, (x,y) =>
                HasDetail(a, darkA, x) && HasDetail(b, darkB, y) && SimilarStructure(darkA[x], darkB[y]) &&
                Difference(a, x, b, y, FrameBytes * 8) <= FrameBytes * 8,
                (x,y) => DifferentFrame(a, darkA, b, darkB, x, y));
        }

        private static void CheckDifferentBody(PartialPair match, byte[] a, DarkFrame[] darkA, byte[] b, DarkFrame[] darkB)
        {
            PartialEdgeMatches.CheckShortBody(match, (x, y) => DifferentFrame(a, darkA, b, darkB, x, y));
        }

        private static bool DifferentFrame(byte[] a, DarkFrame[] darkA, byte[] b, DarkFrame[] darkB, int x, int y)
        {
            return x < darkA.Length && y < darkB.Length &&
                (Difference(a, x, b, y, FrameBytes * 32) > FrameBytes * 32 || DifferentSubjects(darkA[x], darkB[y]) ||
                 (darkA[x].IsDark && darkB[y].IsDark && Math.Min(darkA[x].Edges, darkB[y].Edges) >= 5 &&
                    !SimilarStructure(darkA[x], darkB[y])));
        }

        private static int BestPreview(Timeline prior, byte[] b, DarkFrame[] queryDark, int first, int last, int delta)
        {
            byte[] a = prior.Data;
            int middle = (first + last) / 2, chosen = middle;
            double best = Double.MaxValue;
            int lastCompared = first - 1, center = 0, next = 0;
            // Prefer a detailed matching image and a small neighborhood that stays in the same
            // scene on both timelines. An exact cut at the midpoint can otherwise mislead review.
            for (int q = first + 1; q < last; q++)
            {
                int f = q + delta;
                if (!HasDetail(a, prior.Dark, f) || !HasDetail(b, queryDark, q)) continue;
                // Consecutive candidate previews share two of their three aligned frame pairs.
                int previous = center;
                if (q == lastCompared + 1) center = next;
                else
                {
                    previous = Difference(a, f - 1, b, q - 1, Int32.MaxValue);
                    center = Difference(a, f, b, q, Int32.MaxValue);
                }
                next = Difference(a, f + 1, b, q + 1, Int32.MaxValue);
                lastCompared = q;
                int adjacent = Math.Max(previous, next);
                int variation = Math.Max(Difference(a, f - 1, a, f + 1, Int32.MaxValue),
                    Difference(b, q - 1, b, q + 1, Int32.MaxValue));
                double score = (1.5 * center + adjacent + variation * .75) / FrameBytes +
                    3.0 * Math.Abs(q - middle) / (last - first);
                if (score < best) { best = score; chosen = q; }
            }
            return chosen;
        }
    }
}
