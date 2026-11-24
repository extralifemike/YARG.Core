using System;
using System.Collections.Generic;
using System.IO;
using YARG.Core.Chart.RealGuitar.Rocksmith;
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
        /// <summary>Seconds added to the arrangements' (scaled) times.</summary>
        public double Offset;
        /// <summary>Speed correction: YARG time = arrangement time × TimeScale + Offset.</summary>
        public double TimeScale = 1;

        /// <summary>Converts a time in the arrangement to a time in the YARG song.</summary>
        public double ToSongTime(double arrangementTime) => arrangementTime * TimeScale + Offset;
        public RealGuitarSyncResult? AutoSync;
        public string SourcePath = string.Empty;
    }

    public static class RealGuitarLinker
    {
        /// <summary>The pro guitar instruments a linked chart fills.</summary>
        public const Instrument GUITAR_INSTRUMENT = Instrument.ProGuitar_22Fret;
        public const Instrument BASS_INSTRUMENT = Instrument.ProBass_22Fret;

        /// <summary>
        /// Adds the linked arrangements to a freshly loaded chart. Parts the song already charts natively are
        /// left alone. If the link's offset is "auto", the offset is worked out and saved back to the link file.
        /// </summary>
        /// <returns>Whether anything was added.</returns>
        public static bool Apply(SongChart chart, RealGuitarLink link)
        {
            string sourcePath = link.SourcePath;
            if (!File.Exists(sourcePath))
            {
                YargLogger.LogWarning($"Linked real guitar chart not found: {sourcePath}");
                return false;
            }

            List<RealGuitarArrangement> arrangements;
            try
            {
                arrangements = RocksmithConverter.LoadPsarc(sourcePath);
            }
            catch (Exception ex)
            {
                YargLogger.LogException(ex, $"Could not load linked real guitar chart {sourcePath}");
                return false;
            }

            var guitar = chart.ProGuitar_22Fret.IsEmpty ? RealGuitarLink.FindArrangement(arrangements, link.Guitar) : null;
            var bass = chart.ProBass_22Fret.IsEmpty ? RealGuitarLink.FindArrangement(arrangements, link.Bass) : null;

            if (link.HasGuitar && guitar == null && chart.ProGuitar_22Fret.IsEmpty)
                YargLogger.LogWarning($"No '{link.Guitar}' arrangement in {sourcePath}. Found: {Names(arrangements)}");
            if (link.HasBass && bass == null && chart.ProBass_22Fret.IsEmpty)
                YargLogger.LogWarning($"No '{link.Bass}' arrangement in {sourcePath}. Found: {Names(arrangements)}");
            if (guitar == null && bass == null)
                return false;

            var info = new RealGuitarChartInfo
            {
                Guitar = guitar,
                Bass = bass,
                SourcePath = sourcePath,
            };

            if (link.Offset.HasValue)
            {
                info.Offset = link.Offset.Value;
                info.TimeScale = link.TimeScale;
            }
            else
            {
                // Every arrangement in the CDLC is evidence, not just the linked ones
                var sync = RealGuitarSync.FindSync(arrangements, chart);
                info.AutoSync = sync;
                info.Offset = sync.Offset;
                // Below 0.001% (3 ms over a 5-minute song) a speed difference is just measurement noise
                info.TimeScale = Math.Abs(sync.TimeScale - 1) > 1e-5 ? sync.TimeScale : 1;
                YargLogger.LogInfo($"Real guitar auto-sync for {link.SongFolder}: {sync}");

                if (sync.Confidence < RealGuitarSync.CONFIDENT)
                {
                    // Too unsure to save; it will be worked out again next time
                    YargLogger.LogWarning("Real guitar auto-sync is unsure. Check the timing and set \"offset\" in " +
                        $"{RealGuitarLink.GetPath(link.SongFolder)} by hand if it is off.");
                }
                else
                {
                    link.Offset = sync.Offset;
                    link.TimeScale = info.TimeScale;
                    link.AutoOffsetConfidence = sync.Confidence;
                    try
                    {
                        link.Save();
                    }
                    catch (Exception ex)
                    {
                        YargLogger.LogException(ex, "Could not save the real guitar offset");
                    }
                }
            }

            if (guitar != null)
                chart.ProGuitar_22Fret = RealGuitarTrackBuilder.Build(guitar, GUITAR_INSTRUMENT, chart.SyncTrack,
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
