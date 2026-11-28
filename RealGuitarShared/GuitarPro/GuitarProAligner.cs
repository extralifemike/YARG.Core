using System;
using System.Collections.Generic;
using System.Linq;

namespace YARG.Core.Chart.RealGuitar.GuitarPro
{
    /// <summary>What a song chart part is: which of its notes a tab track is compared against.</summary>
    public enum ChartPart
    {
        Guitar,
        Rhythm,
        Bass,
        Keys,
        Drums,
    }

    /// <summary>Where a tab sits in a song: song quarter note = tab quarter note × Scale + Shift.</summary>
    public sealed class GuitarProAlignment
    {
        public double Scale = 1;
        public double ShiftQuarters;
        /// <summary>How well the tab's rhythm matched the song's charts (0..1).</summary>
        public double Confidence;
        /// <summary>How far ahead of the runner-up this alignment was (0..1).</summary>
        public double Margin;
        public string Details = string.Empty;
        public SyncTrack SyncTrack = null!;

        /// <summary>
        /// Where each played bar of the tab starts in the song (song quarter notes), when the tab and the song
        /// differ in places (sections left out or added). Null: the whole tab uses <see cref="ShiftQuarters"/>.
        /// </summary>
        public List<(double TabStart, double SongStart)>? BarMap;

        /// <summary>Tab bars with no place in the song (1-based, as played), for the report.</summary>
        public readonly List<string> Notes = new();

        /// <summary>The song position (quarter notes) of a position in the tab.</summary>
        public double ToSongQuarter(double tabQuarter)
        {
            if (BarMap == null || BarMap.Count == 0)
                return tabQuarter * Scale + ShiftQuarters;
            int lo = 0, hi = BarMap.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) >> 1;
                if (BarMap[mid].TabStart <= tabQuarter + 1e-9) lo = mid; else hi = mid - 1;
            }
            var (tabStart, songStart) = BarMap[lo];
            return double.IsNaN(songStart) ? double.NaN : songStart + (tabQuarter - tabStart) * Scale;
        }

        /// <summary>The song time (seconds) of a position in the tab (quarter notes), or NaN if it isn't in the song.</summary>
        public double ToSeconds(double tabQuarter)
        {
            double songQuarter = ToSongQuarter(tabQuarter);
            if (double.IsNaN(songQuarter))
                return double.NaN;
            if (songQuarter < 0)
                return double.NaN;
            return SyncTrack.TickToTime((uint) Math.Round(songQuarter * SyncTrack.Resolution));
        }
    }

    /// <summary>
    /// Lines a Guitar Pro tab up with a YARG / Clone Hero song by comparing when its notes are played with the
    /// song's own guitar, bass and drum charts. The tab is laid on the song's beat map, so tempo changes and
    /// drift in the recording are followed exactly.
    /// </summary>
    public static class GuitarProAligner
    {
        private const double MATCH_WINDOW = 0.06;
        private const double STEP = 0.25; // a sixteenth note

        public static List<double> ChartOnsets(SongChart chart, ChartPart part)
        {
            var times = new List<double>();
            void Add<TNote>(InstrumentTrack<TNote> track) where TNote : Note<TNote>
            {
                if (track.IsEmpty || !track.TryGetDifficulty(Difficulty.Expert, out var difficulty))
                    return;
                foreach (var note in difficulty.Notes)
                    times.Add(note.Time);
            }

            switch (part)
            {
                case ChartPart.Guitar: Add(chart.FiveFretGuitar); break;
                case ChartPart.Rhythm:
                    Add(chart.FiveFretRhythm);
                    if (times.Count == 0) Add(chart.FiveFretCoop);
                    if (times.Count == 0) Add(chart.FiveFretGuitar);
                    break;
                case ChartPart.Bass: Add(chart.FiveFretBass); break;
                case ChartPart.Keys: Add(chart.Keys); break;
                case ChartPart.Drums:
                    Add(chart.ProDrums);
                    if (times.Count == 0) Add(chart.FourLaneDrums);
                    if (times.Count == 0) Add(chart.FiveLaneDrums);
                    break;
            }
            times.Sort();
            return times;
        }

        /// <summary>
        /// Finds where the tab sits in the song. Each pair says which tab track to compare with which part of
        /// the song's chart; more pairs (drums especially) make it surer.
        /// </summary>
        public static GuitarProAlignment Align(GpSong song, SongChart chart, IReadOnlyList<(int Track, ChartPart Part)> pairs)
        {
            var sync = chart.SyncTrack;
            double resolution = sync.Resolution;

            // The song's quarter-note grid, sampled finely, for fast quarter → time lookups
            uint lastTick = Math.Max(sync.GetLastTick(), (uint) (resolution * 4));
            double songQuarters = lastTick / resolution + 64;
            const int perQuarter = 16;
            var grid = new double[(int) (songQuarters * perQuarter) + 2];
            for (int i = 0; i < grid.Length; i++)
                grid[i] = sync.TickToTime((uint) Math.Round(i * resolution / perQuarter));

            double Time(double songQuarter)
            {
                if (songQuarter < 0) return double.NaN;
                double index = songQuarter * perQuarter;
                int i = (int) index;
                if (i + 1 >= grid.Length) return double.NaN;
                return grid[i] + (grid[i + 1] - grid[i]) * (index - i);
            }

            var tracks = new List<(List<double> Tab, List<double> Song)>();
            foreach (var (track, part) in pairs)
            {
                var reference = ChartOnsets(chart, part);
                var onsets = GuitarProConverter.Onsets(song, track);
                if (reference.Count > 0 && onsets.Count > 0)
                    tracks.Add((onsets, reference));
            }

            var result = new GuitarProAlignment { SyncTrack = sync };
            if (tracks.Count == 0)
            {
                result.Details = "The song's chart has nothing to compare the tab with.";
                return result;
            }

            double Score(double scale, double shift, out int matched, out int total)
            {
                matched = 0;
                total = 0;
                double score = 0;
                foreach (var (tab, reference) in tracks)
                {
                    double first = reference[0] - 2, last = reference[^1] + 2;
                    int inSong = 0, hits = 0;
                    foreach (double quarter in tab)
                    {
                        double time = Time(quarter * scale + shift);
                        if (double.IsNaN(time) || time < first || time > last)
                            continue;
                        inSong++;
                        if (Near(reference, time))
                            hits++;
                    }
                    // F1 of the tab's notes against the chart's
                    score += 2.0 * hits / (inSong + reference.Count);
                    matched += hits;
                    total += inSong;
                }
                return score / tracks.Count;
            }

            double tabLength = tracks.Max(t => t.Tab[^1]) + 4;
            double best = -1, second = -1, bestScale = 1, bestShift = 0;
            foreach (double scale in new[] { 1.0, 2.0, 0.5 })
            {
                double from = -tabLength * scale, to = songQuarters;
                // Coarse: a sixteenth at a time
                var scores = new List<(double Shift, double Score)>();
                for (double shift = Math.Floor(from); shift <= to; shift += STEP)
                    scores.Add((shift, Score(scale, shift, out _, out _)));

                foreach (var (shift, score) in scores)
                {
                    if (score > best)
                    {
                        // The old best counts as runner-up only if it's a different place (not a neighbouring step)
                        if (Math.Abs(shift - bestShift) > 1 || Math.Abs(scale - bestScale) > 1e-9)
                            second = best;
                        best = score;
                        bestScale = scale;
                        bestShift = shift;
                    }
                    else if (score > second && (Math.Abs(shift - bestShift) > 1 || Math.Abs(scale - bestScale) > 1e-9))
                    {
                        second = score;
                    }
                }
            }

            Score(bestScale, bestShift, out int m, out int t);
            result.Scale = bestScale;
            result.ShiftQuarters = bestShift;

            // Bar by bar: follow the song through sections the tab leaves out, adds or orders differently
            AlignBars(song, tracks, Time, songQuarters, result);
            if (result.BarMap != null)
            {
                m = 0; t = 0;
                foreach (var (tab, reference) in tracks)
                {
                    double first = reference[0] - 2, last = reference[^1] + 2;
                    foreach (double quarter in tab)
                    {
                        double sq = result.ToSongQuarter(quarter);
                        double time = double.IsNaN(sq) ? double.NaN : Time(sq);
                        if (double.IsNaN(time) || time < first || time > last) continue;
                        t++;
                        if (Near(reference, time)) m++;
                    }
                }
                best = Math.Max(best, t > 0 ? (double) m / t : 0);
            }
            result.Confidence = Math.Max(0, best);
            result.Margin = best > 0 ? Math.Max(0, (best - Math.Max(0, second)) / best) : 0;
            result.Details = $"{m} of {t} tab notes line up with the song's chart" +
                (Math.Abs(bestScale - 1) > 1e-9 ? $" (tab beats ×{bestScale})" : "");
            return result;
        }

        /// <summary>
        /// Places each played bar of the tab in the song, moving forward only: normally right after the previous
        /// bar, but a tab bar may be left out (the song doesn't have it) or the song may run on ahead of the tab
        /// (bars the tab leaves out), each at a stiff cost, so only clear evidence moves anything. Dynamic
        /// programming over (tab bar, song position).
        /// </summary>
        private static void AlignBars(GpSong song, List<(List<double> Tab, List<double> Song)> tracks,
            Func<double, double> time, double songQuarters, GuitarProAlignment result)
        {
            const double GRID = 0.25;          // song positions considered: every sixteenth note
            const float JUMP_PENALTY = 16f;    // in matched notes
            const float DROP_PENALTY = 16f;
            const double MAX_AHEAD = 128;      // how far the song may run ahead of the tab at once (quarter notes)

            var bars = GuitarProConverter.PlayedBars(song);
            int barCount = bars.Count;
            if (barCount < 4)
                return;
            double scale = result.Scale;
            var lengths = new int[barCount];
            for (int i = 0; i < barCount; i++)
                lengths[i] = Math.Max(1, (int) Math.Round(song.MasterBars[bars[i].MasterBar].Length * scale / GRID));

            var barOnsets = new List<(double Offset, int Track)>[barCount];
            for (int i = 0; i < barCount; i++) barOnsets[i] = new List<(double, int)>();
            for (int k = 0; k < tracks.Count; k++)
            {
                int b = 0;
                foreach (double quarter in tracks[k].Tab)
                {
                    while (b + 1 < barCount && bars[b + 1].Start <= quarter + 1e-9) b++;
                    barOnsets[b].Add(((quarter - bars[b].Start) * scale, k));
                }
            }

            int positions = (int) (songQuarters / GRID) + 1;
            double first = tracks.Min(t => t.Song[0]) - 1, last = tracks.Max(t => t.Song[^1]) + 1;

            float BarScore(int i, int p)
            {
                double start = p * GRID;
                float score = 0;
                foreach (var (offset, k) in barOnsets[i])
                {
                    double t = time(start + offset);
                    if (double.IsNaN(t) || t < first || t > last) continue;
                    score += Near(tracks[k].Song, t) ? 1f : -0.5f;
                }
                return score;
            }

            // value[c]: best total with the next bar due at song position c
            int globalStart = (int) Math.Round((result.ShiftQuarters + bars[0].Start * scale) / GRID);
            var value = new float[positions];
            for (int c = 0; c < positions; c++)
                value[c] = c == globalStart ? 0 : -JUMP_PENALTY;

            // choice[i, c']: for the cursor c' after bar i, where bar i went (-1 dropped) and the cursor before it
            var placedAt = new int[barCount, positions];
            var cursorBefore = new int[barCount, positions];
            int ahead = (int) (MAX_AHEAD / GRID);

            for (int i = 0; i < barCount; i++)
            {
                var next = new float[positions];
                for (int c = 0; c < positions; c++) next[c] = float.NegativeInfinity;
                bool empty = barOnsets[i].Count == 0;

                // Best earlier cursor for a jump to position p (the song ran ahead to p)
                var windowBest = new float[positions];
                var windowFrom = new int[positions];
                for (int p = 0; p < positions; p++)
                {
                    float bestValue = float.NegativeInfinity;
                    int bestFrom = -1;
                    for (int c = Math.Max(0, p - ahead); c < p; c++)
                    {
                        if (value[c] > bestValue) { bestValue = value[c]; bestFrom = c; }
                    }
                    windowBest[p] = bestValue;
                    windowFrom[p] = bestFrom;
                }

                for (int p = 0; p < positions; p++)
                {
                    float own = empty ? 0 : BarScore(i, p);
                    int after = p + lengths[i];
                    if (after >= positions) continue;

                    // Straight on
                    float straight = value[p] + own;
                    if (straight > next[after])
                    {
                        next[after] = straight;
                        placedAt[i, after] = p;
                        cursorBefore[i, after] = p;
                    }
                    // The song ran ahead to p
                    float jumped = windowBest[p] - JUMP_PENALTY + own;
                    if (windowFrom[p] >= 0 && jumped > next[after])
                    {
                        next[after] = jumped;
                        placedAt[i, after] = p;
                        cursorBefore[i, after] = windowFrom[p];
                    }
                }

                // Or the bar isn't in the song
                if (!empty)
                {
                    for (int c = 0; c < positions; c++)
                    {
                        float dropped = value[c] - DROP_PENALTY;
                        if (dropped > next[c])
                        {
                            next[c] = dropped;
                            placedAt[i, c] = -1;
                            cursorBefore[i, c] = c;
                        }
                    }
                }
                value = next;
            }

            int end = 0;
            for (int c = 1; c < positions; c++)
                if (value[c] > value[end]) end = c;

            var placed = new int[barCount];
            for (int i = barCount - 1, c = end; i >= 0; i--)
            {
                placed[i] = placedAt[i, c];
                c = cursorBefore[i, c];
            }

            // Report the changes from playing straight through
            var map = new List<(double, double)>(barCount);
            bool straightThrough = true;
            int expected = placed[0];
            for (int i = 0; i < barCount; i++)
            {
                if (placed[i] < 0)
                {
                    straightThrough = false;
                    result.Notes.Add($"Tab bar {bars[i].MasterBar + 1} doesn't fit anywhere in the song; left out");
                    map.Add((bars[i].Start, double.NaN));
                    continue;
                }
                if (i > 0 && placed[i] != expected)
                {
                    straightThrough = false;
                    double gap = (placed[i] - expected) * GRID;
                    result.Notes.Add($"Before tab bar {bars[i].MasterBar + 1}: the song runs {gap / scale:0.#} beats " +
                        $"({time(placed[i] * GRID) - time(expected * GRID):0.0} s) the tab leaves out");
                }
                map.Add((bars[i].Start, placed[i] * GRID));
                expected = placed[i] + lengths[i];
            }

            if (straightThrough)
            {
                result.BarMap = null;
                result.ShiftQuarters = placed[0] * GRID - bars[0].Start * scale;
            }
            else
            {
                result.BarMap = map;
            }
        }

        private static bool Near(List<double> sorted, double time)
        {
            int lo = 0, hi = sorted.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (sorted[mid] < time - MATCH_WINDOW) lo = mid + 1;
                else if (sorted[mid] > time + MATCH_WINDOW) hi = mid - 1;
                else return true;
            }
            return false;
        }
    }
}
