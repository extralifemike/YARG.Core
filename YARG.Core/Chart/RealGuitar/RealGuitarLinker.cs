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
        /// <summary>Seconds added to the arrangements' times.</summary>
        public double Offset;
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
            }
            else
            {
                var sync = SyncBest(chart, guitar, bass);
                info.AutoSync = sync;
                info.Offset = sync.Offset;
                YargLogger.LogInfo($"Real guitar auto-sync for {link.SongFolder}: {sync}");

                if (sync.Confidence < 0.3)
                {
                    // Too unsure to save; it will be worked out again next time
                    YargLogger.LogWarning("Real guitar auto-sync is unsure. Check the timing and set \"offset\" in " +
                        $"{RealGuitarLink.GetPath(link.SongFolder)} by hand if it is off.");
                }
                else
                {
                    link.Offset = sync.Offset;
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
                chart.ProGuitar_22Fret = RealGuitarTrackBuilder.Build(guitar, GUITAR_INSTRUMENT, chart.SyncTrack, info.Offset);
            if (bass != null)
                chart.ProBass_22Fret = RealGuitarTrackBuilder.Build(bass, BASS_INSTRUMENT, chart.SyncTrack, info.Offset);

            chart.RealGuitar = info;
            return true;
        }

        /// <summary>
        /// The guitar and bass arrangements come from the same CDLC, so they share one offset. Each is synced and
        /// the more confident result is used.
        /// </summary>
        private static RealGuitarSyncResult SyncBest(SongChart chart, RealGuitarArrangement? guitar, RealGuitarArrangement? bass)
        {
            RealGuitarSyncResult? best = null;
            foreach (var arrangement in new[] { guitar, bass })
            {
                if (arrangement == null)
                    continue;

                var result = RealGuitarSync.FindOffset(arrangement, chart);
                if (best == null || result.Confidence > best.Value.Confidence)
                    best = result;
            }
            return best ?? default;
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
