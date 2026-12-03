using System;
using System.Collections.Generic;

namespace YARG.Core.Chart.RealGuitar
{
    public readonly struct RealGuitarSyncResult
    {
        /// <summary>Seconds added to the arrangement's times (after scaling).</summary>
        public readonly double Offset;
        /// <summary>
        /// Speed correction: YARG time = source time × TimeScale + Offset. Differs from 1 when the other chart's audio
        /// runs at a very slightly different speed from the YARG song's.
        /// </summary>
        public readonly double TimeScale;
        /// <summary>0..1. Results below <see cref="RealGuitarSync.CONFIDENT"/> should be checked by hand.</summary>
        public readonly double Confidence;
        /// <summary>Average fraction of notes that line up, over every (arrangement, YARG part) comparison.</summary>
        public readonly double MatchFraction;
        /// <summary>The same for the best different answer (the runner-up).</summary>
        public readonly double RunnerUpMatchFraction;
        public readonly int Comparisons;
        /// <summary>Typical remaining timing difference between matched notes, in milliseconds.</summary>
        public readonly double ResidualMs;

        public RealGuitarSyncResult(double offset, double timeScale, double confidence, double matchFraction,
            double runnerUpMatchFraction, int comparisons, double residualMs)
        {
            Offset = offset;
            TimeScale = timeScale;
            Confidence = confidence;
            MatchFraction = matchFraction;
            RunnerUpMatchFraction = runnerUpMatchFraction;
            Comparisons = comparisons;
            ResidualMs = residualMs;
        }

        public override string ToString() =>
            $"offset {Offset:+0.000;-0.000}s, speed {TimeScale:0.00000}, {MatchFraction:P0} of notes line up " +
            $"(runner-up {RunnerUpMatchFraction:P0}) over {Comparisons} comparisons, notes within ~{ResidualMs:F0} ms, " +
            $"confidence {Confidence:F2}";
    }

    /// <summary>
    /// Works out how an external chart's timing maps onto a YARG song by comparing when notes happen.
    /// </summary>
    /// <remarks>
    /// Every arrangement of the other chart is compared with every charted YARG part (guitar, bass, drums, keys).
    /// <list type="number">
    /// <item>Candidates: for each comparison, the strongest offsets from two searches. One votes over the offsets
    /// between every pair of notes (precise when the rhythm is distinctive); the other cross-correlates how busy
    /// each chart is over time (follows the song's structure, so a steady strum cannot fool it).</item>
    /// <item>Each candidate is sharpened by note-level voting nearby, then a straight line is fitted through the
    /// matched notes' differences, giving an offset and a speed correction (the two recordings may run at very
    /// slightly different speeds).</item>
    /// <item>Every candidate is scored by how well ALL comparisons line up with it at once. Only the true answer
    /// fits every part; one a beat off fits the steady parts but not the distinctive ones.</item>
    /// </list>
    /// Confidence comes from how clearly the winner beats the best different answer, and how well it fits overall.
    /// </remarks>
    public static class RealGuitarSync
    {
        /// <summary>Results at or above this are trusted and saved.</summary>
        public const double CONFIDENT = 0.4;

        private const double MAX_OFFSET = 60.0;   // seconds searched either way
        private const double VOTE_BIN = 0.005;
        private const double COARSE_BIN = 0.05;
        private const double SMOOTHING = 0.75;    // seconds (gaussian sigma) for the density curves
        private const int PEAKS_PER_SEARCH = 3;
        private const double FINE_WINDOW = 0.6;   // seconds either side of a candidate
        private const double FINE_BIN = 0.002;
        private const double TOLERANCE = 0.05;    // notes this close count as lined up
        private const double FIT_TOLERANCE = 0.08;
        private const double SAME_ANSWER = 0.03;  // candidates this close are the same answer
        private const double CLEAR_MARGIN = 0.06; // winning by this much (in match fraction) is a clear win
        private const double GOOD_MATCH = 0.5;    // this much of the notes lining up is a good fit
        private const double MAX_SPEED_ERROR = 0.01;
        private const int MIN_NOTES = 20;

        public static RealGuitarSyncResult FindSync(IReadOnlyList<RealGuitarArrangement> arrangements, SongChart chart)
        {
            var references = new List<List<double>>();
            foreach (var reference in GetReferences(chart))
            {
                if (reference.Count >= MIN_NOTES)
                    references.Add(reference);
            }

            var sources = new List<List<double>>();
            foreach (var arrangement in arrangements)
            {
                var source = new List<double>();
                foreach (var ev in arrangement.GetEvents(1.0))
                {
                    if (source.Count == 0 || ev.Time - source[^1] > 0.001)
                        source.Add(ev.Time);
                }
                if (source.Count >= MIN_NOTES)
                    sources.Add(source);
            }

            var pairs = new List<(List<double> Source, List<double> Reference)>();
            foreach (var source in sources)
            {
                foreach (var reference in references)
                    pairs.Add((source, reference));
            }

            if (pairs.Count == 0)
                return new RealGuitarSyncResult(0, 1, 0, 0, 0, 0, 0);

            // Gather candidate answers from every comparison
            var candidates = new List<(double Offset, double Scale)>();
            foreach (var (source, reference) in pairs)
            {
                var starts = new List<double>();
                starts.AddRange(VotePeaks(source, reference));
                starts.AddRange(DensityPeaks(source, reference));
                foreach (double start in starts)
                {
                    double fine = FineOffset(source, reference, start);
                    if (TryFit(source, reference, fine, 1, out double offset, out double scale, out _))
                        candidates.Add((offset, scale));
                }
            }

            if (candidates.Count == 0)
                return new RealGuitarSyncResult(0, 1, 0, 0, 0, pairs.Count, 0);

            // Score each distinct candidate against every comparison at once
            candidates.Sort((a, b) => a.Offset.CompareTo(b.Offset));
            var scored = new List<(double Offset, double Scale, double Score)>();
            double lastOffset = double.NegativeInfinity;
            foreach (var (offset, scale) in candidates)
            {
                if (offset - lastOffset < 0.01)
                    continue;
                lastOffset = offset;
                scored.Add((offset, scale, JointMatch(pairs, offset, scale)));
            }

            var best = scored[0];
            foreach (var candidate in scored)
            {
                if (candidate.Score > best.Score)
                    best = candidate;
            }

            double runnerUp = 0;
            foreach (var candidate in scored)
            {
                if (Math.Abs(candidate.Offset - best.Offset) > SAME_ANSWER && candidate.Score > runnerUp)
                    runnerUp = candidate.Score;
            }

            // Final fit through every comparison's matched notes together
            JointFit(pairs, best.Offset, best.Scale, out double finalOffset, out double finalScale, out double residual);
            double finalScore = JointMatch(pairs, finalOffset, finalScale);
            if (finalScore < best.Score)
            {
                finalOffset = best.Offset;
                finalScale = best.Scale;
                finalScore = best.Score;
            }

            double confidence = Math.Min(1, (finalScore - runnerUp) / CLEAR_MARGIN) * Math.Min(1, finalScore / GOOD_MATCH);
            confidence = Math.Max(0, confidence);

            return new RealGuitarSyncResult(finalOffset, finalScale, confidence, finalScore, runnerUp, pairs.Count,
                residual * 1000);
        }

        /// <summary>Average, over every comparison, of the fraction of notes that line up.</summary>
        private static double JointMatch(List<(List<double> Source, List<double> Reference)> pairs, double offset, double scale)
        {
            double total = 0;
            foreach (var (source, reference) in pairs)
            {
                int matched = 0;
                foreach (double s in source)
                {
                    if (Math.Abs(NearestDifference(reference, s * scale + offset)) <= TOLERANCE)
                        matched++;
                }
                total += matched / (double) source.Count;
            }
            return total / pairs.Count;
        }

        private static void JointFit(List<(List<double> Source, List<double> Reference)> pairs, double offset, double scale,
            out double finalOffset, out double finalScale, out double residual)
        {
            var xs = new List<double>();
            var ys = new List<double>();
            foreach (var (source, reference) in pairs)
            {
                foreach (double s in source)
                {
                    double difference = NearestDifference(reference, s * scale + offset);
                    if (Math.Abs(difference) <= TOLERANCE)
                    {
                        xs.Add(s);
                        ys.Add(difference);
                    }
                }
            }

            finalOffset = offset;
            finalScale = scale;
            residual = 0;
            if (xs.Count < MIN_NOTES)
                return;

            FitTrimmed(xs, ys, out double slope, out double intercept, out residual);
            // y = reference - (s * scale + offset) = slope * s + intercept
            double newScale = scale + slope;
            if (Math.Abs(newScale - 1) > MAX_SPEED_ERROR)
                return;
            finalScale = newScale;
            finalOffset = offset + intercept;
        }

        private static IEnumerable<List<double>> GetReferences(SongChart chart)
        {
            yield return Onsets(chart.FiveFretGuitar);
            yield return Onsets(chart.FiveFretBass);
            yield return Onsets(chart.FiveFretRhythm);
            yield return Onsets(chart.FiveFretCoop);
            yield return Onsets(chart.Keys);

            // Six-fret and the drum variants usually duplicate the parts above; only use them when those are missing
            if (chart.FiveFretGuitar.IsEmpty)
                yield return Onsets(chart.SixFretGuitar);
            if (chart.FiveFretBass.IsEmpty)
                yield return Onsets(chart.SixFretBass);

            var drums = Onsets(chart.ProDrums);
            yield return drums.Count > 0 ? drums : Onsets(chart.FourLaneDrums);
        }

        private static List<double> Onsets<TNote>(InstrumentTrack<TNote> track)
            where TNote : Note<TNote>
        {
            var onsets = new List<double>();
            if (track.TryGetDifficulty(Difficulty.Expert, out var difficulty))
            {
                foreach (var note in difficulty.Notes)
                    onsets.Add(note.Time);
            }
            return onsets;
        }

        /// <summary>Strongest offsets when every pair of notes votes for the offset between them.</summary>
        private static List<double> VotePeaks(List<double> source, List<double> reference)
        {
            int binCount = (int) (2 * MAX_OFFSET / VOTE_BIN) + 1;
            var votes = new double[binCount];
            int spread = (int) (TOLERANCE / VOTE_BIN);
            int start = 0;
            foreach (double s in source)
            {
                while (start < reference.Count && reference[start] < s - MAX_OFFSET)
                    start++;
                for (int r = start; r < reference.Count && reference[r] <= s + MAX_OFFSET; r++)
                {
                    int center = (int) Math.Round((reference[r] - s + MAX_OFFSET) / VOTE_BIN);
                    for (int k = -spread; k <= spread; k++)
                    {
                        int bin = center + k;
                        if (bin >= 0 && bin < binCount)
                            votes[bin] += 1.0 - Math.Abs(k) / (double) (spread + 1);
                    }
                }
            }
            return TopPeaks(votes, VOTE_BIN, -MAX_OFFSET, 0.15);
        }

        /// <summary>Strongest offsets when cross-correlating how busy each chart is over time.</summary>
        private static List<double> DensityPeaks(List<double> source, List<double> reference)
        {
            double length = Math.Max(source[^1], reference[^1]) + 5;
            int n = (int) (length / COARSE_BIN) + 1;
            var a = Density(source, n);
            var b = Density(reference, n);

            int maxLag = (int) (MAX_OFFSET / COARSE_BIN);
            var scores = new double[2 * maxLag + 1];
            for (int lag = -maxLag; lag <= maxLag; lag++)
            {
                // reference[i + lag] against source[i]
                int from = Math.Max(0, -lag);
                int to = Math.Min(n, n - lag);
                double score = 0;
                for (int i = from; i < to; i++)
                    score += a[i] * b[i + lag];
                scores[lag + maxLag] = score;
            }
            return TopPeaks(scores, COARSE_BIN, -MAX_OFFSET, 1.0);
        }

        private static List<double> TopPeaks(double[] curve, double step, double start, double separation)
        {
            var peaks = new List<double>();
            var taken = new bool[curve.Length];
            int radius = (int) (separation / step);
            for (int p = 0; p < PEAKS_PER_SEARCH; p++)
            {
                int best = -1;
                for (int i = 0; i < curve.Length; i++)
                {
                    if (!taken[i] && (best < 0 || curve[i] > curve[best]))
                        best = i;
                }
                if (best < 0)
                    break;
                peaks.Add(start + best * step);
                for (int i = Math.Max(0, best - radius); i <= Math.Min(curve.Length - 1, best + radius); i++)
                    taken[i] = true;
            }
            return peaks;
        }

        private static double[] Density(List<double> times, int n)
        {
            var counts = new double[n];
            foreach (double t in times)
            {
                int i = (int) (t / COARSE_BIN);
                if (i >= 0 && i < n)
                    counts[i]++;
            }

            int radius = (int) (3 * SMOOTHING / COARSE_BIN);
            var kernel = new double[2 * radius + 1];
            for (int k = -radius; k <= radius; k++)
            {
                double x = k * COARSE_BIN / SMOOTHING;
                kernel[k + radius] = Math.Exp(-0.5 * x * x);
            }

            var smoothed = new double[n];
            for (int i = 0; i < n; i++)
            {
                if (counts[i] == 0)
                    continue;
                for (int k = -radius; k <= radius; k++)
                {
                    int j = i + k;
                    if (j >= 0 && j < n)
                        smoothed[j] += counts[i] * kernel[k + radius];
                }
            }

            // Zero mean, unit variance
            double mean = 0;
            foreach (double v in smoothed) mean += v;
            mean /= n;
            double variance = 0;
            foreach (double v in smoothed) variance += (v - mean) * (v - mean);
            double sd = Math.Sqrt(variance / n) + 1e-9;
            for (int i = 0; i < n; i++)
                smoothed[i] = (smoothed[i] - mean) / sd;
            return smoothed;
        }

        /// <summary>Near the coarse answer, every pair of nearby notes votes for the offset between them.</summary>
        private static double FineOffset(List<double> source, List<double> reference, double center)
        {
            int half = (int) (FINE_WINDOW / FINE_BIN);
            int spread = (int) (TOLERANCE / FINE_BIN);
            var votes = new double[2 * half + 1];

            foreach (double s in source)
            {
                double low = s + center - FINE_WINDOW - TOLERANCE;
                int r = LowerBound(reference, low);
                for (; r < reference.Count && reference[r] <= s + center + FINE_WINDOW + TOLERANCE; r++)
                {
                    int bin = (int) Math.Round((reference[r] - s - center) / FINE_BIN) + half;
                    for (int k = -spread; k <= spread; k++)
                    {
                        int i = bin + k;
                        if (i >= 0 && i < votes.Length)
                            votes[i] += 1.0 - Math.Abs(k) / (double) (spread + 1);
                    }
                }
            }

            int best = 0;
            for (int i = 1; i < votes.Length; i++)
            {
                if (votes[i] > votes[best])
                    best = i;
            }
            return center + (best - half) * FINE_BIN;
        }

        /// <summary>
        /// Fits reference = source × scale + offset through the notes matched near a starting answer, dropping
        /// outliers, so a small speed difference between the two recordings is corrected too.
        /// </summary>
        private static bool TryFit(List<double> source, List<double> reference, double startOffset, double startScale,
            out double offset, out double scale, out double residual)
        {
            var xs = new List<double>();
            var ys = new List<double>();
            foreach (double s in source)
            {
                double difference = NearestDifference(reference, s * startScale + startOffset);
                if (Math.Abs(difference) <= FIT_TOLERANCE)
                {
                    xs.Add(s);
                    ys.Add(difference);
                }
            }

            offset = startOffset;
            scale = startScale;
            residual = 0;
            if (xs.Count < MIN_NOTES || !FitTrimmed(xs, ys, out double slope, out double intercept, out residual))
                return false;

            if (Math.Abs(startScale + slope - 1) > MAX_SPEED_ERROR)
            {
                // Implausible speed difference: keep a plain offset instead
                offset = startOffset + Median(ys);
                return true;
            }

            offset = startOffset + intercept;
            scale = startScale + slope;
            return true;
        }

        /// <summary>Least-squares line, refitted three times without points far from it.</summary>
        private static bool FitTrimmed(List<double> xs, List<double> ys, out double slope, out double intercept,
            out double residual)
        {
            xs = new List<double>(xs);
            ys = new List<double>(ys);
            slope = 0;
            intercept = 0;
            residual = 0;
            for (int pass = 0; pass < 4; pass++)
            {
                FitLine(xs, ys, out slope, out intercept);
                residual = StandardDeviation(xs, ys, slope, intercept);
                if (pass == 3)
                    break;

                double limit = 2.5 * residual + 0.005;
                for (int i = xs.Count - 1; i >= 0; i--)
                {
                    if (Math.Abs(ys[i] - (slope * xs[i] + intercept)) > limit)
                    {
                        xs.RemoveAt(i);
                        ys.RemoveAt(i);
                    }
                }
                if (xs.Count < MIN_NOTES)
                    return false;
            }
            return true;
        }

        private static void FitLine(List<double> xs, List<double> ys, out double slope, out double intercept)
        {
            double mx = 0, my = 0;
            for (int i = 0; i < xs.Count; i++) { mx += xs[i]; my += ys[i]; }
            mx /= xs.Count;
            my /= xs.Count;
            double sxy = 0, sxx = 0;
            for (int i = 0; i < xs.Count; i++)
            {
                sxy += (xs[i] - mx) * (ys[i] - my);
                sxx += (xs[i] - mx) * (xs[i] - mx);
            }
            slope = sxx > 0 ? sxy / sxx : 0;
            intercept = my - slope * mx;
        }

        private static double StandardDeviation(List<double> xs, List<double> ys, double slope, double intercept)
        {
            double sum = 0;
            for (int i = 0; i < xs.Count; i++)
            {
                double r = ys[i] - (slope * xs[i] + intercept);
                sum += r * r;
            }
            return Math.Sqrt(sum / xs.Count);
        }

        private static double Median(List<double> values)
        {
            var sorted = new List<double>(values);
            sorted.Sort();
            return sorted[sorted.Count / 2];
        }

        private static double NearestDifference(List<double> reference, double target)
        {
            int index = LowerBound(reference, target);
            double best = double.MaxValue;
            for (int i = Math.Max(0, index - 1); i <= Math.Min(reference.Count - 1, index); i++)
            {
                double difference = reference[i] - target;
                if (Math.Abs(difference) < Math.Abs(best))
                    best = difference;
            }
            return best;
        }

        private static int LowerBound(List<double> values, double target)
        {
            int low = 0, high = values.Count;
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (values[mid] < target)
                    low = mid + 1;
                else
                    high = mid;
            }
            return low;
        }
    }
}
