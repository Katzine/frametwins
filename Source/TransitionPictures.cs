using System;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private sealed partial class ClipTimingChecks
        {
            private static bool NeutralHold(byte[] picture)
            {
                bool black = picture[0] <= 3;
                if (!black && picture[0] < 252) return false;
                for (int p = 0; p < picture.Length; p++)
                    if (black ? picture[p] > 3 : picture[p] < 252) return false;
                return true;
            }

            private static string ClassifyTransition(TransitionRun run, double fps)
            {
                int count = run.Clips.Count;
                if (count < 3) return null;
                bool opening = run.PriorClip == null || (run.Begin <= fps * .5 && NeutralHold(run.PriorClip));
                bool closing = run.NextClip == null;
                var weights = new double[count];
                // First try a global fade against black or white, including the case
                // where the source is already partly faded. A flat clip hold is allowed
                // only as part of an established progression.
                foreach (int neutral in new[] { 0, 255 })
                    for (int direction = 0; direction < 2; direction++)
                        if (FitsRun(run, null, neutral, direction != 0, weights) && SmoothTransition(weights, opening, closing))
                        {
                            if (opening && weights[count - 1] > weights[0]) return "Fade in";
                            if (closing && weights[0] > weights[count - 1]) return "Fade out";
                            return "Fade transition";
                        }
                // A cross-dissolve must be explained by the aligned moving footage
                // AND one actual, spatially distinct shot beside this interval.
                foreach (var anchor in run.Anchors)
                    for (int direction = 0; direction < 2; direction++)
                        if (FitsRun(run, anchor, 0, direction != 0, weights) &&
                            (SmoothTransition(weights, opening, closing) || InternalRamp(weights, opening, closing)))
                            return opening ? "Opening transition" : closing ? "Closing transition" : "Crossfade";
                if (!opening && !closing && AcrossCut(run, weights)) return "Crossfade";
                return null;
            }

            private static bool InternalRamp(double[] weights, bool opening, bool closing)
            {
                if (opening || closing) return false;
                int last = weights.Length - 1;
                if (weights[0] < .4 && weights[last] > .75) return SmoothTransition(weights, true, false);
                return weights[last] < .4 && weights[0] > .75 && SmoothTransition(weights, false, true);
            }

            private static bool AcrossCut(TransitionRun run, double[] weights)
            {
                // When the dissolve straddles a hard cut, the aligned source switches
                // shots halfway through it. On each side retain the moving aligned shot
                // and fit the other contributor to the actual source picture beside the cut.
                for (int direction = 0; direction < 2; direction++)
                {
                    var hard = direction == 0 ? run.Sources : run.Clips;
                    int split = 0, largest = 0;
                    for (int i = 1; i < hard.Count; i++)
                    {
                        int delta = 0;
                        for (int p = 0; p < PictureBytes; p += 29) delta += Math.Abs(hard[i][p] - hard[i - 1][p]);
                        if (delta > largest) { largest = delta; split = i; }
                    }
                    if (split == 0 || largest < 12 * (PictureBytes / 29)) continue;
                    byte[] before = direction == 0 ? hard[split - 1] : run.PriorSource;
                    byte[] after = direction == 0 ? hard[split] : run.NextSource;
                    if (before == null || after == null) continue;
                    bool fits = true;
                    for (int i = 0; fits && i < hard.Count; i++)
                    {
                        var output = direction == 0 ? run.Clips[i] : run.Sources[i];
                        double w;
                        fits = FitsPicture(hard[i], output, i < split ? after : before, 0, direction != 0, out w);
                        weights[i] = i < split ? 1 - w : w;
                    }
                    if (fits && weights[0] < .4 && weights[weights.Length - 1] > .75 && SmoothTransition(weights, true, false))
                        return true;
                }
                return false;
            }

            private static bool FitsRun(TransitionRun run, byte[] anchor, int neutral, bool sourceBlended, double[] weights)
            {
                for (int i = 0; i < weights.Length; i++)
                {
                    byte[] basePicture = sourceBlended ? run.Clips[i] : run.Sources[i];
                    byte[] output = sourceBlended ? run.Sources[i] : run.Clips[i];
                    if (!FitsPicture(basePicture, output, anchor, neutral, sourceBlended, out weights[i])) return false;
                }
                return true;
            }

            private static bool FitsPicture(byte[] basePicture, byte[] output, byte[] anchor, int neutral,
                bool sourceBlended, out double alpha)
            {
                alpha = 0;
                if (anchor == null && !sourceBlended && NeutralHold(output) && Math.Abs(output[0] - neutral) <= 3) return true;
                double dot = 0, energy = 0;
                for (int j = 0; j < PictureBytes; j += 7)
                {
                    int back = anchor == null ? neutral : anchor[j], delta = basePicture[j] - back;
                    dot += delta * (output[j] - back); energy += delta * delta;
                }
                if (energy < 9 * (PictureBytes / 7)) return false;
                alpha = dot / energy;
                // Fades in both encodes can cross shortly before they reach full
                // opacity. The brighter picture must still agree in every tile.
                double upper = anchor == null && !sourceBlended ? 1.15 : 1;
                if (alpha < -.015 || alpha > upper + .015 || (sourceBlended && alpha < .28)) return false;
                alpha = Math.Max(0, Math.Min(upper, alpha));
                double visibility = sourceBlended ? alpha : 1;
                double localLimit = Math.Min(9, 1.5 + 9 * visibility);
                double wholeLimit = Math.Min(4, .8 + 4 * visibility);
                int w = (int)Math.Round(alpha * 1024);
                int total = 0;
                for (int y = 0; y < FineHeight; y += 4)
                    for (int x = 0; x < FineWidth; x += 4)
                    {
                        int tile = 0;
                        for (int row = 0; row < 4; row++)
                        {
                            int j = ((y + row) * FineWidth + x) * 3;
                            for (int end = j + 12; j < end; j++)
                            {
                                int back = anchor == null ? neutral : anchor[j];
                                int predicted = (w * basePicture[j] + (1024 - w) * back + 512) >> 10;
                                if (w > 1024) predicted = Math.Max(0, Math.Min(255, predicted));
                                tile += Math.Abs(predicted - output[j]);
                            }
                        }
                        if (tile > localLimit * 48) return false;
                        total += tile;
                    }
                return total <= wholeLimit * PictureBytes;
            }

            private static bool SmoothTransition(double[] values, bool opening, bool closing)
            {
                // A flash frame, persistent tint or opaque cutaway is insufficient.
                // Require several distinct opacity levels and a continuous ramp.
                double min = 1, max = 0;
                int middle = 0, trough = 0;
                for (int i = 0; i < values.Length; i++)
                {
                    if (values[i] < min) { min = values[i]; trough = i; }
                    max = Math.Max(max, values[i]);
                    if (i > 0 && Math.Abs(values[i] - values[i - 1]) > .36) return false;
                    if (values[i] > .035 && values[i] < .965) middle++;
                }
                if (middle < 3 || max - min < .15) return false;
                if (opening && max - values[values.Length - 1] < .065 && Monotone(values, 0, values.Length - 1, 1)) return true;
                if (closing && max - values[0] < .065 && Monotone(values, 0, values.Length - 1, -1)) return true;
                if (values[0] < .60 || values[values.Length - 1] < .60 || trough == 0 || trough == values.Length - 1) return false;
                return Monotone(values, 0, trough, -1) && Monotone(values, trough, values.Length - 1, 1);
            }

            private static bool Monotone(double[] values, int first, int last, int sign)
            {
                double peak = sign * values[first];
                for (int i = first + 1; i <= last; i++)
                {
                    double level = sign * values[i];
                    if (level < peak - .055) return false;
                    peak = Math.Max(peak, level);
                }
                return true;
            }
        }
    }
}
