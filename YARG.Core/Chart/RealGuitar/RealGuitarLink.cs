using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YARG.Core.Logging;

namespace YARG.Core.Chart.RealGuitar
{
    /// <summary>
    /// The contents of a song folder's <c>realguitar.json</c>: links a YARG song to an external real guitar
    /// chart (a Rocksmith CDLC .psarc) and says which arrangement plays which pro guitar part.
    /// </summary>
    /// <example>
    /// <code>
    /// {
    ///   "source": "D:/Rocksmith CDLC/4-Non-Blondes_Whats-Up_v4_p.psarc",
    ///   "guitar": "Lead",
    ///   "bass": "Bass",
    ///   "offset": "auto",
    ///   "timeScale": 1.0
    /// }
    /// </code>
    /// <c>source</c> may be absolute or relative to the song folder. <c>guitar</c> and <c>bass</c> name an
    /// arrangement (Lead, Rhythm, Combo, Bass, or the CDLC's own arrangement name), or are left out.
    /// <c>offset</c> is the number of seconds added to the CDLC's times to line them up with the YARG song's
    /// audio, or "auto" to work it out on the next load (the result is then written back here). <c>timeScale</c>
    /// corrects a slight speed difference between the CDLC's audio and the song's: YARG time = CDLC time × timeScale
    /// + offset. It is optional (1 = same speed) and is set together with an automatic offset.
    /// </example>
    public sealed class RealGuitarLink
    {
        public const string FILE_NAME = "realguitar.json";

        /// <summary>Path to the CDLC, as written in the file.</summary>
        public string Source = string.Empty;

        /// <summary>Arrangement for pro guitar, or null.</summary>
        public string? Guitar;

        /// <summary>Arrangement for pro bass, or null.</summary>
        public string? Bass;

        /// <summary>Seconds added to every (scaled) CDLC time. Null means "auto".</summary>
        public double? Offset;

        /// <summary>Speed correction, see the class remarks. 1 = same speed.</summary>
        public double TimeScale = 1;

        /// <summary>How confident the last automatic sync was (0..1), for information only.</summary>
        public double? AutoOffsetConfidence;

        /// <summary>The folder the link file lives in.</summary>
        public string SongFolder = string.Empty;

        public bool HasGuitar => !string.IsNullOrEmpty(Guitar);
        public bool HasBass => !string.IsNullOrEmpty(Bass);

        /// <summary>The CDLC path resolved against the song folder.</summary>
        public string SourcePath => Path.IsPathRooted(Source) ? Source : Path.GetFullPath(Path.Combine(SongFolder, Source));

        public static string GetPath(string songFolder) => Path.Combine(songFolder, FILE_NAME);

        /// <summary>
        /// Reads the link file from a song folder. Returns null if there is none or it cannot be used.
        /// This is called for every song on startup, so a folder without a link costs one file check.
        /// </summary>
        public static RealGuitarLink? TryLoad(string songFolder)
        {
            string path = GetPath(songFolder);
            if (!File.Exists(path))
                return null;

            try
            {
                var root = JObject.Parse(File.ReadAllText(path));
                var link = new RealGuitarLink
                {
                    SongFolder = songFolder,
                    Source = (string?) root["source"] ?? string.Empty,
                    Guitar = (string?) root["guitar"],
                    Bass = (string?) root["bass"],
                    AutoOffsetConfidence = (double?) root["autoOffsetConfidence"],
                    TimeScale = (double?) root["timeScale"] ?? 1,
                };
                if (link.TimeScale <= 0.9 || link.TimeScale >= 1.1)
                    link.TimeScale = 1;

                var offset = root["offset"];
                if (offset != null && offset.Type is JTokenType.Float or JTokenType.Integer)
                    link.Offset = (double) offset;

                if (link.Source.Length == 0 || (!link.HasGuitar && !link.HasBass))
                {
                    YargLogger.LogWarning($"{path} needs a source and at least one of guitar or bass. Ignoring it.");
                    return null;
                }

                return link;
            }
            catch (Exception ex)
            {
                YargLogger.LogException(ex, $"Could not read {path}");
                return null;
            }
        }

        public void Save()
        {
            var root = new JObject
            {
                ["source"] = Source,
            };
            if (HasGuitar)
                root["guitar"] = Guitar;
            if (HasBass)
                root["bass"] = Bass;
            root["offset"] = Offset.HasValue ? new JValue(Math.Round(Offset.Value, 4)) : new JValue("auto");
            if (Offset.HasValue && Math.Abs(TimeScale - 1) > 1e-5)
                root["timeScale"] = Math.Round(TimeScale, 7);
            if (AutoOffsetConfidence.HasValue)
                root["autoOffsetConfidence"] = Math.Round(AutoOffsetConfidence.Value, 2);

            File.WriteAllText(GetPath(SongFolder), root.ToString(Formatting.Indented));
        }

        /// <summary>
        /// Picks the arrangement a link names: by exact arrangement name first, then by type.
        /// </summary>
        public static RealGuitarArrangement? FindArrangement(System.Collections.Generic.IReadOnlyList<RealGuitarArrangement> arrangements,
            string? name)
        {
            if (string.IsNullOrEmpty(name))
                return null;

            foreach (var arrangement in arrangements)
            {
                if (string.Equals(arrangement.Name, name, StringComparison.OrdinalIgnoreCase))
                    return arrangement;
            }

            if (Enum.TryParse<RealGuitarArrangementType>(name, true, out var type))
            {
                foreach (var arrangement in arrangements)
                {
                    if (arrangement.Type == type)
                        return arrangement;
                }
            }

            return null;
        }
    }
}
