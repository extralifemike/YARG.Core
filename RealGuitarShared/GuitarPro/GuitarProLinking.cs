using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using YARG.Core;
using YARG.Core.Chart;
using YARG.Core.Chart.RealGuitar;
using YARG.Core.Chart.RealGuitar.GuitarPro;

namespace RealGuitarShared
{
    /// <summary>What a Guitar Pro track is used for.</summary>
    public enum TabRole
    {
        None,
        Lead,
        Rhythm,
        Bass,
    }

    public sealed class TabTrackInfo
    {
        public int Index;
        public string Name = string.Empty;
        public string Tuning = string.Empty;
        public int Notes;
        public bool IsPercussion;
        public TabRole Role;
    }

    public sealed class TabLinkResult
    {
        public bool Saved;
        public GuitarProAlignment? Alignment;
        /// <summary>How well it lined up (0..1), and the least that's saved without asking.</summary>
        public double? Confidence;
        public double GoodConfidence = GuitarProLinking.GOOD_CONFIDENCE;
        public readonly List<string> Report = new();
        public readonly List<string> Warnings = new();
    }

    /// <summary>
    /// Turns a Guitar Pro tab into a Real Guitar chart for a YARG / Clone Hero song folder: lines the tab up
    /// with the song's own chart, converts the chosen tracks and links them (realguitar-tab.json +
    /// realguitar.json).
    /// </summary>
    public static class GuitarProLinking
    {
        public const string ARRANGEMENT_FILE = "realguitar-tab.json";
        /// <summary>A tab must line up at least this well (0..1) to be saved without asking.</summary>
        public const double GOOD_CONFIDENCE = 0.5;

        private static readonly string[] NoteNames = { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };

        public static List<TabTrackInfo> DescribeTracks(GpSong song)
        {
            var tracks = new List<TabTrackInfo>();
            for (int i = 0; i < song.Tracks.Count; i++)
            {
                var t = song.Tracks[i];
                tracks.Add(new TabTrackInfo
                {
                    Index = i,
                    Name = t.Name.Length > 0 ? t.Name : $"Track {i + 1}",
                    Tuning = t.IsPercussion ? "drums" : string.Join(" ", t.Tuning.Select(m => NoteNames[((m % 12) + 12) % 12])) +
                        (t.Capo > 0 ? $" (capo {t.Capo})" : ""),
                    Notes = t.Bars.Sum(b => b.Beats.Sum(x => x.Notes.Count)),
                    IsPercussion = t.IsPercussion,
                });
            }
            GuessRoles(song, tracks);
            return tracks;
        }

        /// <summary>Picks lead, rhythm and bass tracks from their names, then the busiest remaining guitars.</summary>
        public static void GuessRoles(GpSong song, List<TabTrackInfo> tracks)
        {
            bool Has(string name, params string[] words) =>
                words.Any(w => name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
            bool NotGuitar(TabTrackInfo t) => t.IsPercussion || t.Notes == 0 ||
                Has(t.Name, "vocal", "voice", "voix", "piano", "key", "synth", "string", "organ", "drum", "perc", "brass", "sax", "violin", "choir");

            foreach (var t in tracks) t.Role = TabRole.None;
            var candidates = tracks.Where(t => !NotGuitar(t)).ToList();

            var bass = candidates.FirstOrDefault(t => Has(t.Name, "bass", "basse", "bajo", "baixo")) ??
                candidates.FirstOrDefault(t => GuitarProConverter.LooksLikeBass(song.Tracks[t.Index]));
            if (bass != null) bass.Role = TabRole.Bass;

            var guitars = candidates.Where(t => t.Role == TabRole.None && !GuitarProConverter.LooksLikeBass(song.Tracks[t.Index])).ToList();
            var rhythm = guitars.FirstOrDefault(t => Has(t.Name, "rhythm", "rythm", "rhythme", "ritmo", "rítmica"));
            var lead = guitars.FirstOrDefault(t => t != rhythm && Has(t.Name, "lead", "leade", "solo", "melod"));
            if (rhythm != null) rhythm.Role = TabRole.Rhythm;
            if (lead != null) lead.Role = TabRole.Lead;

            // Otherwise: the first guitars, the busier one as rhythm when there are two
            var rest = guitars.Where(t => t.Role == TabRole.None).ToList();
            if (lead == null && rest.Count > 0)
            {
                lead = rest[0];
                lead.Role = TabRole.Lead;
                rest.RemoveAt(0);
            }
            if (rhythm == null && rest.Count > 0)
                rest[0].Role = TabRole.Rhythm;
        }

        /// <summary>The song's chart file (notes.mid or notes.chart), or null.</summary>
        public static string? FindChart(string songFolder)
        {
            foreach (var name in new[] { "notes.mid", "notes.midi", "notes.chart" })
            {
                string path = Path.Combine(songFolder, name);
                if (File.Exists(path))
                    return path;
            }
            return null;
        }

        /// <summary>The link file's current source, or null if there is no link.</summary>
        public static string? ExistingSource(string songFolder)
        {
            try
            {
                string path = RealGuitarLink.GetPath(songFolder);
                if (!File.Exists(path))
                    return null;
                return (string?) JObject.Parse(File.ReadAllText(path))["source"] ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        /// <summary>Lines the tab up with the song (without writing anything).</summary>
        public static GuitarProAlignment Align(GpSong song, SongChart chart, IReadOnlyList<TabTrackInfo> tracks)
        {
            var pairs = new List<(int, ChartPart)>();
            foreach (var t in tracks)
            {
                switch (t.Role)
                {
                    case TabRole.Lead: pairs.Add((t.Index, ChartPart.Guitar)); break;
                    case TabRole.Rhythm: pairs.Add((t.Index, ChartPart.Rhythm)); break;
                    case TabRole.Bass: pairs.Add((t.Index, ChartPart.Bass)); break;
                }
                // Drums are the surest guide to where the tab sits, when both have them
                if (t.IsPercussion && t.Notes > 0)
                    pairs.Add((t.Index, ChartPart.Drums));
            }
            return GuitarProAligner.Align(song, chart, pairs);
        }

        /// <summary>
        /// Converts and links the tab. If the tab lines up poorly, nothing is written unless
        /// <paramref name="saveAnyway"/> is set (check <see cref="TabLinkResult.Alignment"/> and ask).
        /// </summary>
        public static TabLinkResult Link(string songFolder, string tabPath, GpSong song, IReadOnlyList<TabTrackInfo> tracks,
            bool saveAnyway)
        {
            var result = new TabLinkResult();
            string? chartPath = FindChart(songFolder);
            if (chartPath == null)
            {
                result.Report.Add("This song folder has no notes.mid or notes.chart (packed .sng songs aren't supported).");
                return result;
            }
            if (!tracks.Any(t => t.Role != TabRole.None))
            {
                result.Report.Add("Choose at least one track to use as Lead, Rhythm or Bass.");
                return result;
            }

            var chart = SongChart.FromFile(ParseSettings.Default, chartPath);
            var alignment = Align(song, chart, tracks);
            result.Alignment = alignment;
            result.Confidence = alignment.Confidence;
            result.Report.Add($"Lined up with the song: {alignment.Details}. Match {alignment.Confidence:P0}.");
            double firstBar = alignment.ToSeconds(GuitarProConverter.PlayedBars(song).FirstOrDefault().Start);
            if (!double.IsNaN(firstBar))
                result.Report.Add($"The tab's first bar starts {FormatTime(firstBar)} into the song.");
            foreach (var note in alignment.Notes)
                result.Report.Add("  " + note);

            if (alignment.Confidence < GOOD_CONFIDENCE && !saveAnyway)
            {
                result.Report.Add("The tab doesn't line up well with this song (different song, version, or a very " +
                    "different arrangement?). Nothing was saved.");
                return result;
            }

            var arrangements = new List<RealGuitarArrangement>();
            var names = new Dictionary<TabRole, string> { [TabRole.Lead] = "Lead", [TabRole.Rhythm] = "Rhythm", [TabRole.Bass] = "Bass" };
            var types = new Dictionary<TabRole, RealGuitarArrangementType>
            {
                [TabRole.Lead] = RealGuitarArrangementType.Lead,
                [TabRole.Rhythm] = RealGuitarArrangementType.Rhythm,
                [TabRole.Bass] = RealGuitarArrangementType.Bass,
            };
            foreach (var role in new[] { TabRole.Lead, TabRole.Rhythm, TabRole.Bass })
            {
                var track = tracks.FirstOrDefault(t => t.Role == role);
                if (track == null)
                    continue;
                var arrangement = GuitarProConverter.Convert(song, track.Index, types[role], names[role],
                    alignment.ToSeconds, result.Warnings);
                int events = arrangement.GetEvents(1).Count;
                if (events == 0)
                {
                    result.Warnings.Add($"{track.Name}: no notes fall inside the song; skipped.");
                    continue;
                }
                arrangements.Add(arrangement);
                result.Report.Add($"{names[role]}: \"{track.Name}\", {events} notes and chords.");
            }
            if (arrangements.Count == 0)
            {
                result.Report.Add("Nothing to save.");
                return result;
            }

            // Keep a copy of the tab beside the chart, and an existing Rocksmith link's file
            string tabCopy = "realguitar-tab" + Path.GetExtension(tabPath).ToLowerInvariant();
            try
            {
                if (!string.Equals(Path.GetFullPath(tabPath), Path.GetFullPath(Path.Combine(songFolder, tabCopy)),
                    StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(tabPath, Path.Combine(songFolder, tabCopy), true);
                }
            }
            catch (Exception)
            {
                tabCopy = Path.GetFileName(tabPath);
            }

            string linkPath = RealGuitarLink.GetPath(songFolder);
            string? existing = ExistingSource(songFolder);
            if (existing != null && !string.Equals(existing, ARRANGEMENT_FILE, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(linkPath, linkPath + ".before-tab", true);
                result.Report.Add($"The previous link (to {Path.GetFileName(existing)}) was kept as realguitar.json.before-tab.");
            }

            RealGuitarArrangementFile.Save(Path.Combine(songFolder, ARRANGEMENT_FILE), arrangements, tabCopy);
            var link = new RealGuitarLink
            {
                SongFolder = songFolder,
                Source = ARRANGEMENT_FILE,
                Guitar = arrangements.Any(a => a.Name == "Lead") ? "Lead" : null,
                Rhythm = arrangements.Any(a => a.Name == "Rhythm") ? "Rhythm" : null,
                Bass = arrangements.Any(a => a.Name == "Bass") ? "Bass" : null,
                Offset = 0,
                AutoOffsetConfidence = Math.Round(alignment.Confidence, 2),
            };
            link.Save();

            result.Saved = true;
            result.Report.Add($"Saved. In YARG, rescan your songs, then pick Real Guitar / Real Bass for this song.");
            return result;
        }

        private static string FormatTime(double seconds) =>
            $"{(int) (seconds / 60)}:{seconds % 60:00.0}";
    }
}
