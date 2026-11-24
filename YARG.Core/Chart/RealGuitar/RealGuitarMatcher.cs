using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using YARG.Core.Chart.RealGuitar.Rocksmith;
using YARG.Core.Logging;
using YARG.Core.Song;

namespace YARG.Core.Chart.RealGuitar
{
    /// <summary>A CDLC file's identity, read from its manifests only (no chart data).</summary>
    public sealed class CdlcInfo
    {
        public string Path = string.Empty;
        public string Artist = string.Empty;
        public string Title = string.Empty;
        public double SongLength;
        public readonly List<(string Name, RealGuitarArrangementType Type, bool IsBonus)> Arrangements = new();
    }

    /// <summary>A suggested link between a YARG song and a CDLC.</summary>
    public sealed class RealGuitarMatch
    {
        public SongEntry Song = null!;
        public CdlcInfo Cdlc = null!;
        /// <summary>1 = artist and title match exactly (after normalising); lower is fuzzier.</summary>
        public double Score;
        public string? Guitar;
        public string? Bass;
        /// <summary>The song folder already has a link file.</summary>
        public bool AlreadyLinked;
    }

    /// <summary>
    /// Matches a folder of Rocksmith CDLC against the YARG song library and writes link files.
    /// </summary>
    public static class RealGuitarMatcher
    {
        /// <summary>Reads the artist, title and arrangements of every .psarc under a folder.</summary>
        public static List<CdlcInfo> ScanCdlcFolder(string folder)
        {
            var result = new List<CdlcInfo>();
            foreach (var path in Directory.EnumerateFiles(folder, "*.psarc", SearchOption.AllDirectories))
            {
                try
                {
                    using var archive = new PsarcArchive(path);
                    var manifests = RocksmithManifest.FindArrangements(archive);
                    if (manifests.Count == 0)
                        continue;

                    var info = new CdlcInfo
                    {
                        Path = path,
                        Artist = manifests[0].ArtistName,
                        Title = manifests[0].SongName,
                        SongLength = manifests[0].SongLength,
                    };
                    foreach (var manifest in manifests)
                    {
                        var type = manifest.IsBass ? RealGuitarArrangementType.Bass
                            : manifest.IsLead && manifest.IsRhythm ? RealGuitarArrangementType.Combo
                            : manifest.IsRhythm ? RealGuitarArrangementType.Rhythm
                            : RealGuitarArrangementType.Lead;
                        info.Arrangements.Add((manifest.ArrangementName, type, manifest.IsBonus));
                    }
                    result.Add(info);
                }
                catch (Exception ex)
                {
                    YargLogger.LogException(ex, $"Skipping unreadable CDLC {path}");
                }
            }
            return result;
        }

        /// <summary>
        /// Finds the best YARG song for each CDLC. Only songs stored as plain folders can be linked.
        /// </summary>
        /// <param name="minimumScore">Matches below this are dropped (1 = exact artist and title).</param>
        public static List<RealGuitarMatch> Match(IEnumerable<SongEntry> songs, IEnumerable<CdlcInfo> cdlcs,
            double minimumScore = 0.85)
        {
            // Index songs by normalised title
            var byTitle = new Dictionary<string, List<SongEntry>>();
            foreach (var song in songs)
            {
                if (song.SubType != EntryType.Ini || !Directory.Exists(song.ActualLocation))
                    continue;

                string title = Normalize(song.Name.Original);
                if (!byTitle.TryGetValue(title, out var list))
                    byTitle[title] = list = new List<SongEntry>();
                list.Add(song);
            }

            var matches = new List<RealGuitarMatch>();
            foreach (var cdlc in cdlcs)
            {
                if (!byTitle.TryGetValue(Normalize(cdlc.Title), out var candidates))
                    continue;

                RealGuitarMatch? best = null;
                string artist = Normalize(cdlc.Artist);
                foreach (var song in candidates)
                {
                    string songArtist = Normalize(song.Artist.Original);
                    double score = artist == songArtist ? 1.0
                        : songArtist.Contains(artist) || artist.Contains(songArtist) ? 0.9
                        : 0.0;
                    if (score == 0)
                        continue;

                    // Very different lengths suggest a different version (live, extended, edit)
                    double yargLength = song.SongLengthSeconds;
                    if (cdlc.SongLength > 0 && yargLength > 0)
                    {
                        double ratio = Math.Abs(cdlc.SongLength - yargLength) / Math.Max(cdlc.SongLength, yargLength);
                        if (ratio > 0.15)
                            score -= 0.2;
                    }

                    if (best == null || score > best.Score)
                        best = new RealGuitarMatch { Song = song, Cdlc = cdlc, Score = score };
                }

                if (best == null || best.Score < minimumScore)
                    continue;

                best.Guitar = PickGuitar(cdlc);
                best.Bass = PickBass(cdlc);
                best.AlreadyLinked = File.Exists(RealGuitarLink.GetPath(best.Song.ActualLocation));
                matches.Add(best);
            }

            return matches;
        }

        /// <summary>
        /// Writes a link file for a match, with the offset left on "auto". Existing links are kept unless
        /// <paramref name="overwrite"/> is set.
        /// </summary>
        public static bool WriteLink(RealGuitarMatch match, bool overwrite = false)
        {
            if (match.AlreadyLinked && !overwrite)
                return false;
            if (match.Guitar == null && match.Bass == null)
                return false;

            var link = new RealGuitarLink
            {
                SongFolder = match.Song.ActualLocation,
                Source = match.Cdlc.Path,
                Guitar = match.Guitar,
                Bass = match.Bass,
            };
            link.Save();
            return true;
        }

        // Lead first, then combo, then rhythm; main arrangements before bonus ones
        private static string? PickGuitar(CdlcInfo cdlc)
        {
            foreach (var type in new[] { RealGuitarArrangementType.Lead, RealGuitarArrangementType.Combo, RealGuitarArrangementType.Rhythm })
            {
                foreach (bool bonus in new[] { false, true })
                {
                    foreach (var arrangement in cdlc.Arrangements)
                    {
                        if (arrangement.Type == type && arrangement.IsBonus == bonus)
                            return arrangement.Name;
                    }
                }
            }
            return null;
        }

        private static string? PickBass(CdlcInfo cdlc)
        {
            foreach (bool bonus in new[] { false, true })
            {
                foreach (var arrangement in cdlc.Arrangements)
                {
                    if (arrangement.Type == RealGuitarArrangementType.Bass && arrangement.IsBonus == bonus)
                        return arrangement.Name;
                }
            }
            return null;
        }

        /// <summary>
        /// Lowercase, no accents, no punctuation, no leading "the", "and" for "&amp;", and no trailing
        /// bracketed notes such as "(Remastered)".
        /// </summary>
        public static string Normalize(string text)
        {
            string s = text.Trim();

            // Drop trailing (…) or […] annotations
            while (s.Length > 0 && (s[^1] == ')' || s[^1] == ']'))
            {
                int open = s.LastIndexOfAny(new[] { '(', '[' });
                if (open <= 0)
                    break;
                s = s.Substring(0, open).TrimEnd();
            }

            s = s.Replace("&", " and ").ToLowerInvariant().Normalize(NormalizationForm.FormD);

            var builder = new StringBuilder(s.Length);
            bool space = false;
            foreach (char c in s)
            {
                var category = CharUnicodeInfo.GetUnicodeCategory(c);
                if (category == UnicodeCategory.NonSpacingMark)
                    continue;
                if (char.IsLetterOrDigit(c))
                {
                    if (space && builder.Length > 0)
                        builder.Append(' ');
                    builder.Append(c);
                    space = false;
                }
                else if (char.IsWhiteSpace(c) || c == '-' || c == '_' || c == '/')
                {
                    space = true;
                }
                // other punctuation (apostrophes, question marks, dots) is dropped without a space
            }

            string result = builder.ToString();
            if (result.StartsWith("the "))
                result = result.Substring(4);
            return result;
        }
    }
}
