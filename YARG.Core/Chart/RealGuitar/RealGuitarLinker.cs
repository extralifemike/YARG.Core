using System;
using System.Collections.Generic;
using System.IO;
using YARG.Core.Logging;

namespace YARG.Core.Chart.RealGuitar
{
    /// <summary>
    /// What a linked real guitar chart added to a <see cref="SongChart"/>. The pitch detector reads the
    /// arrangements from here for tuning, capo and cent offset.
    /// </summary>
    public sealed class RealGuitarChartInfo
    {
        public RealGuitarArrangement? Guitar;
        public RealGuitarArrangement? Bass;
        public RealGuitarArrangement? Rhythm;
        /// <summary>Seconds added to the arrangements' times (0 for charts made by the Guitar Pro Linker).</summary>
        public double Offset;
        /// <summary>Speed correction: YARG time = arrangement time × TimeScale + Offset.</summary>
        public double TimeScale = 1;

        /// <summary>Converts a time in the arrangement to a time in the YARG song.</summary>
        public double ToSongTime(double arrangementTime) => arrangementTime * TimeScale + Offset;
        public string SourcePath = string.Empty;
    }

    public static class RealGuitarLinker
    {
        /// <summary>The pro guitar instruments a linked chart fills.</summary>
        public const Instrument GUITAR_INSTRUMENT = Instrument.ProGuitar_22Fret;
        public const Instrument BASS_INSTRUMENT = Instrument.ProBass_22Fret;
        /// <summary>Rhythm guitar uses the 17-fret pro guitar slot (shown as Real Guitar (Rhythm)).</summary>
        public const Instrument RHYTHM_INSTRUMENT = Instrument.ProGuitar_17Fret;

        /// <summary>
        /// Adds the linked arrangements (a chart file made by the Guitar Pro Linker, already timed to the song)
        /// to a freshly loaded chart. Parts the song already charts natively are left alone.
        /// </summary>
        /// <returns>Whether anything was added.</returns>
        public static bool Apply(SongChart chart, RealGuitarLink link)
        {
            string sourcePath = link.SourcePath;
            if (!RealGuitarArrangementFile.IsArrangementFile(sourcePath))
            {
                YargLogger.LogWarning($"{RealGuitarLink.GetPath(link.SongFolder)} links to {Path.GetFileName(sourcePath)}, " +
                    "which isn't a real guitar chart file (Rocksmith CDLC links are no longer supported). " +
                    "Make the chart from a Guitar Pro tab with the Guitar Pro Linker.");
                return false;
            }
            if (!File.Exists(sourcePath))
            {
                YargLogger.LogWarning($"Linked real guitar chart not found: {sourcePath}");
                return false;
            }

            List<RealGuitarArrangement> arrangements;
            try
            {
                arrangements = RealGuitarArrangementFile.Load(sourcePath);
            }
            catch (Exception ex)
            {
                YargLogger.LogException(ex, $"Could not load linked real guitar chart {sourcePath}");
                return false;
            }

            var guitar = chart.ProGuitar_22Fret.IsEmpty ? RealGuitarLink.FindArrangement(arrangements, link.Guitar) : null;
            var bass = chart.ProBass_22Fret.IsEmpty ? RealGuitarLink.FindArrangement(arrangements, link.Bass) : null;
            var rhythm = chart.ProGuitar_17Fret.IsEmpty ? RealGuitarLink.FindArrangement(arrangements, link.Rhythm) : null;

            if (link.HasGuitar && guitar == null && chart.ProGuitar_22Fret.IsEmpty)
                YargLogger.LogWarning($"No '{link.Guitar}' arrangement in {sourcePath}. Found: {Names(arrangements)}");
            if (link.HasBass && bass == null && chart.ProBass_22Fret.IsEmpty)
                YargLogger.LogWarning($"No '{link.Bass}' arrangement in {sourcePath}. Found: {Names(arrangements)}");
            if (link.HasRhythm && rhythm == null && chart.ProGuitar_17Fret.IsEmpty)
                YargLogger.LogWarning($"No '{link.Rhythm}' arrangement in {sourcePath}. Found: {Names(arrangements)}");
            if (guitar == null && bass == null && rhythm == null)
                return false;

            var info = new RealGuitarChartInfo
            {
                Guitar = guitar,
                Bass = bass,
                Rhythm = rhythm,
                SourcePath = sourcePath,
                Offset = link.Offset ?? 0,
                TimeScale = 1,
            };

            if (guitar != null)
                chart.ProGuitar_22Fret = RealGuitarTrackBuilder.Build(guitar, GUITAR_INSTRUMENT, chart.SyncTrack,
                    info.Offset, info.TimeScale);
            if (rhythm != null)
                chart.ProGuitar_17Fret = RealGuitarTrackBuilder.Build(rhythm, RHYTHM_INSTRUMENT, chart.SyncTrack,
                    info.Offset, info.TimeScale);
            if (bass != null)
                chart.ProBass_22Fret = RealGuitarTrackBuilder.Build(bass, BASS_INSTRUMENT, chart.SyncTrack,
                    info.Offset, info.TimeScale);

            chart.RealGuitar = info;
            return true;
        }

        private static string Names(List<RealGuitarArrangement> arrangements)
        {
            var names = new List<string>();
            foreach (var arrangement in arrangements)
                names.Add(arrangement.Name);
            return names.Count > 0 ? string.Join(", ", names) : "none";
        }
    }
}
