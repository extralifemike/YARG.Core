using System;
using System.Collections.Generic;

namespace YARG.Core.Chart.RealGuitar
{
    public readonly struct RealGuitarSyncResult
    {
        /// <summary>Seconds to add to the arrangement's times.</summary>
        public readonly double Offset;
        /// <summary>0..1. Below about 0.3 the result should be checked by hand.</summary>
        public readonly double Confidence;
        /// <summary>Fraction of arrangement notes that land on a reference note at this offset.</summary>
        public readonly double MatchFraction;
        /// <summary>The YARG part the arrangement was compared against.</summary>
        public readonly string Reference;

        public RealGuitarSyncResult(double offset, double confidence, double matchFraction, string reference)
        {
            Offset = offset;
            Confidence = confidence;
            MatchFraction = matchFraction;
            Reference = reference;
        }

        public override string ToString() =>
            $"offset {Offset:+0.000;-0.000}s against {Reference} ({MatchFraction:P0} of notes match, confidence {Confidence:F2})";
    }

    /// <summary>
    /// Works out the time offset between an external arrangement and a YARG song by comparing note onsets.
    /// </summary>
    /// <remarks>
    /// Beat grids alone are ambiguous (a steady tempo lines up at every whole beat), but the rhythm of the
    /// notes only lines up at one offset. Every pair of (arrangement note, YARG note) within the search range
    /// votes for the offset between them; the most-voted offset wins and is then refined to the median of the
    /// matched pairs.
    /// </remarks>
    public static class RealGuitarSync
    {
        private const double MAX_OFFSET = 60.0;   // seconds searched either way
        private const double BIN = 0.005;         // 5 ms histogram bins
        private const double TOLERANCE = 0.05;    // a note within 50 ms counts as a match
        private const int MIN_REFERENCE_NOTES = 20;

        public static RealGuitarSyncResult FindOffset(RealGuitarArrangement arrangement, SongChart chart)
        {
            var source = new List<double>();
            foreach (var ev in arrangement.GetEvents(1.0))
            {
                if (source.Count == 0 || ev.Time - source[^1] > 0.001)
                    source.Add(ev.Time);
            }

            var best = new RealGuitarSyncResult(0, 0, 0, "nothing (no notes to compare)");
            if (source.Count == 0)
                return best;

            // Parts that tend to share rhythm with this arrangement, most likely first
            foreach (var (name, reference) in GetReferences(arrangement, chart))
            {
                if (reference.Count < MIN_REFERENCE_NOTES)
                    continue;

                var result = Align(source, reference, name);
                if (result.Confidence > best.Confidence)
                    best = result;
            }

            return best;
        }

        private static IEnumerable<(string, List<double>)> GetReferences(RealGuitarArrangement arrangement, SongChart chart)
        {
            if (arrangement.IsBass)
            {
                yield return ("five-fret bass", Onsets(chart.FiveFretBass));
                yield return ("six-fret bass", Onsets(chart.SixFretBass));
                yield return ("five-fret guitar", Onsets(chart.FiveFretGuitar));
            }
            else
            {
                yield return ("five-fret guitar", Onsets(chart.FiveFretGuitar));
                yield return ("five-fret rhythm", Onsets(chart.FiveFretRhythm));
                yield return ("five-fret co-op guitar", Onsets(chart.FiveFretCoop));
                yield return ("six-fret guitar", Onsets(chart.SixFretGuitar));
                yield return ("five-fret bass", Onsets(chart.FiveFretBass));
            }

            yield return ("drums", Onsets(chart.ProDrums));
            yield return ("drums", Onsets(chart.FourLaneDrums));
            yield return ("keys", Onsets(chart.Keys));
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

        internal static RealGuitarSyncResult Align(List<double> source, List<double> reference, string referenceName)
        {
            int binCount = (int) (2 * MAX_OFFSET / BIN) + 1;
            var votes = new float[binCount];

            // Every pair within range votes for its offset, spread over neighbouring bins
            int spread = (int) (TOLERANCE / BIN);
            int start = 0;
            foreach (double s in source)
            {
                while (start < reference.Count && reference[start] < s - MAX_OFFSET)
                    start++;

                for (int r = start; r < reference.Count && reference[r] <= s + MAX_OFFSET; r++)
                {
                    int center = (int) Math.Round((reference[r] - s + MAX_OFFSET) / BIN);
                    for (int k = -spread; k <= spread; k++)
                    {
                        int bin = center + k;
                        if (bin >= 0 && bin < binCount)
                            votes[bin] += 1f - Math.Abs(k) / (float) (spread + 1);
                    }
                }
            }

            int bestBin = 0;
            for (int i = 1; i < binCount; i++)
            {
                if (votes[i] > votes[bestBin])
                    bestBin = i;
            }

            // The runner-up must be well away from the winner (half a second) to count as a rival
            int exclusion = (int) (0.5 / BIN);
            float secondVotes = 0;
            for (int i = 0; i < binCount; i++)
            {
                if (Math.Abs(i - bestBin) > exclusion && votes[i] > secondVotes)
                    secondVotes = votes[i];
            }

            double coarse = bestBin * BIN - MAX_OFFSET;
            double offset = Refine(source, reference, coarse, out int matched);

            double matchFraction = matched / (double) source.Count;
            double distinctness = votes[bestBin] > 0 ? 1 - secondVotes / votes[bestBin] : 0;
            double confidence = Math.Min(1, matchFraction) * Math.Min(1, distinctness * 2);

            return new RealGuitarSyncResult(offset, confidence, matchFraction, referenceName);
        }

        /// <summary>Median of the differences between matched pairs, and how many matched.</summary>
        private static double Refine(List<double> source, List<double> reference, double offset, out int matched)
        {
            var differences = new List<double>();
            foreach (double s in source)
            {
                double target = s + offset;
                int index = reference.BinarySearch(target);
                if (index < 0)
                    index = ~index;

                double bestDifference = double.MaxValue;
                for (int i = Math.Max(0, index - 1); i <= Math.Min(reference.Count - 1, index); i++)
                {
                    double difference = reference[i] - target;
                    if (Math.Abs(difference) < Math.Abs(bestDifference))
                        bestDifference = difference;
                }

                if (Math.Abs(bestDifference) <= TOLERANCE)
                    differences.Add(bestDifference);
            }

            matched = differences.Count;
            if (differences.Count == 0)
                return offset;

            differences.Sort();
            return offset + differences[differences.Count / 2];
        }
    }
}
