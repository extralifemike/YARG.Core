using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YARG.Core.Logging;

namespace YARG.Core.Chart.RealGuitar
{
    /// <summary>
    /// The contents of a song folder's <c>realguitar.json</c>: links a YARG song to its real guitar chart (a
    /// chart file made from a Guitar Pro tab by the Guitar Pro Linker) and says which arrangement plays which
    /// pro guitar part.
    /// </summary>
    /// <example>
    /// <code>
    /// {
    ///   "source": "realguitar-tab.json",
    ///   "guitar": "Lead",
    ///   "rhythm": "Rhythm",
    ///   "bass": "Bass",
    ///   "offset": 0
    /// }
    /// </code>
    /// <c>source</c> may be absolute or relative to the song folder. <c>guitar</c> (lead), <c>rhythm</c> and
    /// <c>bass</c> name an arrangement in it (Lead, Rhythm, Bass), or are left out. <c>offset</c> is seconds added
    /// to the chart's times (the linker times charts to the song, so 0).
    /// </example>
    public sealed class RealGuitarLink
    {
        public const string FILE_NAME = "realguitar.json";

        /// <summary>Path to the chart file, as written in the link.</summary>
        public string Source = string.Empty;

        /// <summary>Arrangement for pro guitar, or null.</summary>
        public string? Guitar;

        /// <summary>Arrangement for rhythm guitar (played on the 17-fret pro guitar slot), or null.</summary>
        public string? Rhythm;

        /// <summary>Arrangement for pro bass, or null.</summary>
        public string? Bass;

        /// <summary>Seconds added to every chart time.</summary>
        public double? Offset;

        /// <summary>Speed correction, see the class remarks. 1 = same speed.</summary>
        public double TimeScale = 1;

        /// <summary>How well the tab lined up with the song when it was linked (0..1), for information only.</summary>
        public double? AutoOffsetConfidence;

        /// <summary>The folder the link file lives in.</summary>
        public string SongFolder = string.Empty;

        public bool HasGuitar => !string.IsNullOrEmpty(Guitar);
        public bool HasBass => !string.IsNullOrEmpty(Bass);
        public bool HasRhythm => !string.IsNullOrEmpty(Rhythm);

        /// <summary>The chart file's path resolved against the song folder.</summary>
        public string SourcePath => Path.IsPathRooted(Source) ? Source : Path.GetFullPath(Path.Combine(SongFolder, Source));

        public static string GetPath(string songFolder) => Path.Combine(songFolder, FILE_NAME);

        /// <summary>
        /// Packed songs (a .sng file or a Rock Band CON package) can't hold a link inside them, so theirs lives in a
        /// companion folder beside the file: "Song.sng.realguitar" for a .sng, and
        /// "Pack.realguitar\&lt;song&gt;" for each song in a CON package.
        /// </summary>
        public const string COMPANION_SUFFIX = ".realguitar";

        /// <summary>The folder that holds a .sng file's link.</summary>
        public static string SngLinkFolder(string sngPath) => sngPath + COMPANION_SUFFIX;

        /// <summary>The folder that holds the link for one song (by its songs.dta name) in a CON package.</summary>
        public static string ConLinkFolder(string conPath, string songName) =>
            Path.Combine(conPath + COMPANION_SUFFIX, SafeFolderName(songName));

        /// <summary>A song name made safe to use as a folder name.</summary>
        public static string SafeFolderName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var chars = name.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (Array.IndexOf(invalid, chars[i]) >= 0 || chars[i] == ':' || chars[i] == '*' || chars[i] == '?' ||
                    chars[i] == '"' || chars[i] == '<' || chars[i] == '>' || chars[i] == '|' || chars[i] == '/' || chars[i] == '\\')
                {
                    chars[i] = '_';
                }
            }
            string result = new string(chars).Trim().TrimEnd('.');
            return result.Length > 0 ? result : "song";
        }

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
                    Rhythm = (string?) root["rhythm"],
                    AutoOffsetConfidence = (double?) root["autoOffsetConfidence"],
                    TimeScale = (double?) root["timeScale"] ?? 1,
                };
                if (link.TimeScale <= 0.9 || link.TimeScale >= 1.1)
                    link.TimeScale = 1;

                var offset = root["offset"];
                if (offset != null && offset.Type is JTokenType.Float or JTokenType.Integer)
                    link.Offset = (double) offset;

                if (link.Source.Length == 0 || (!link.HasGuitar && !link.HasBass && !link.HasRhythm))
                {
                    YargLogger.LogWarning($"{path} needs a source and at least one of guitar, rhythm or bass. Ignoring it.");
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
            if (HasRhythm)
                root["rhythm"] = Rhythm;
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
