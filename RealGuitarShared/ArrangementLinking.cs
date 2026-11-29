using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using YARG.Core;
using YARG.Core.Chart;
using YARG.Core.Chart.RealGuitar;
using YARG.Core.Chart.RealGuitar.Feedpak;
using YARG.Core.Chart.RealGuitar.Rocksmith;

namespace RealGuitarShared
{
    /// <summary>
    /// Charts that come with their own timing in seconds (feedpak, and .psarc): they are lined up with the song's
    /// chart by when their notes happen, then saved in the same Real Guitar chart file as a Guitar Pro tab.
    /// </summary>
    public static class ArrangementLinking
    {
        public static bool CanRead(string path) =>
            FeedpakReader.LooksLikeFeedpak(path) ||
            (File.Exists(path) && path.EndsWith(".psarc", StringComparison.OrdinalIgnoreCase));

        public sealed class Loaded
        {
            public string Path = string.Empty;
            public string Title = string.Empty;
            public string Artist = string.Empty;
            public List<RealGuitarArrangement> Arrangements = new();
            public readonly List<string> Warnings = new();
        }

        public static Loaded Load(string path)
        {
            var loaded = new Loaded { Path = path };
            if (path.EndsWith(".psarc", StringComparison.OrdinalIgnoreCase))
            {
                loaded.Arrangements = RocksmithConverter.LoadPsarc(path);
                var first = loaded.Arrangements.FirstOrDefault();
                loaded.Title = first?.SongName ?? string.Empty;
                loaded.Artist = first?.ArtistName ?? string.Empty;
            }
            else
            {
                loaded.Arrangements = FeedpakReader.Load(path, loaded.Warnings, out var info);
                loaded.Title = info.Title;
                loaded.Artist = info.Artist;
            }
            if (loaded.Arrangements.Count == 0)
                throw new InvalidDataException("It has no guitar or bass parts.");
            return loaded;
        }

        private static readonly string[] NoteNames = { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };

        /// <summary>The parts as rows for the track list, with Lead / Rhythm / Bass picked from their types.</summary>
        public static List<TabTrackInfo> Describe(Loaded loaded)
        {
            var tracks = new List<TabTrackInfo>();
            for (int i = 0; i < loaded.Arrangements.Count; i++)
            {
                var a = loaded.Arrangements[i];
                var strings = Enumerable.Range(0, a.StringCount).Select(s => NoteNames[((a.GetOpenStringMidi(s) % 12) + 12) % 12]);
                tracks.Add(new TabTrackInfo
                {
                    Index = i,
                    Name = a.Name.Length > 0 ? a.Name : a.Type.ToString(),
                    Tuning = string.Join(" ", strings) + (a.Capo > 0 ? $" (capo {a.Capo})" : ""),
                    Notes = a.GetEvents(1).Count,
                });
            }

            // Main parts first: the first of each type gets its role, a combo part is lead or rhythm if free
            var used = new HashSet<TabRole>();
            foreach (var t in tracks)
            {
                var role = loaded.Arrangements[t.Index].Type switch
                {
                    RealGuitarArrangementType.Lead => TabRole.Lead,
                    RealGuitarArrangementType.Rhythm => TabRole.Rhythm,
                    RealGuitarArrangementType.Bass => TabRole.Bass,
                    _ => TabRole.None,
                };
                if (role != TabRole.None && used.Add(role)) t.Role = role;
            }
            foreach (var t in tracks.Where(t => t.Role == TabRole.None &&
                loaded.Arrangements[t.Index].Type == RealGuitarArrangementType.Combo))
            {
                if (used.Add(TabRole.Lead)) t.Role = TabRole.Lead;
                else if (used.Add(TabRole.Rhythm)) t.Role = TabRole.Rhythm;
            }
            return tracks;
        }

        /// <summary>
        /// Lines the parts up with the song and saves them. If they line up poorly, nothing is written unless
        /// <paramref name="saveAnyway"/> is set (check <see cref="TabLinkResult.Confidence"/> and ask).
        /// </summary>
        public static TabLinkResult Link(string songFolder, Loaded loaded, IReadOnlyList<TabTrackInfo> tracks, bool saveAnyway)
        {
            var result = new TabLinkResult { GoodConfidence = RealGuitarSync.CONFIDENT };
            string? chartPath = GuitarProLinking.FindChart(songFolder);
            if (chartPath == null)
            {
                result.Report.Add("This song folder has no notes.mid or notes.chart (packed .sng songs aren't supported).");
                return result;
            }
            var chosen = tracks.Where(t => t.Role != TabRole.None).ToList();
            if (chosen.Count == 0)
            {
                result.Report.Add("Choose at least one part to use as Lead, Rhythm or Bass.");
                return result;
            }

            var chart = SongChart.FromFile(ParseSettings.Default, chartPath);
            var sync = RealGuitarSync.FindSync(chosen.Select(t => loaded.Arrangements[t.Index]).ToList(), chart);
            result.Confidence = sync.Confidence;
            result.Report.Add($"Lined up with the song: {sync}.");
            if (sync.Confidence < RealGuitarSync.CONFIDENT && !saveAnyway)
            {
                result.Report.Add("It doesn't line up well with this song (different song, version, or a very " +
                    "different arrangement?). Nothing was saved.");
                return result;
            }

            var names = new Dictionary<TabRole, string> { [TabRole.Lead] = "Lead", [TabRole.Rhythm] = "Rhythm", [TabRole.Bass] = "Bass" };
            var types = new Dictionary<TabRole, RealGuitarArrangementType>
            {
                [TabRole.Lead] = RealGuitarArrangementType.Lead,
                [TabRole.Rhythm] = RealGuitarArrangementType.Rhythm,
                [TabRole.Bass] = RealGuitarArrangementType.Bass,
            };
            // A fresh copy to move onto the song's timeline, so the loaded parts can be linked again
            var fresh = Load(loaded.Path).Arrangements;
            var arrangements = new List<RealGuitarArrangement>();
            foreach (var role in new[] { TabRole.Lead, TabRole.Rhythm, TabRole.Bass })
            {
                var track = chosen.FirstOrDefault(t => t.Role == role);
                if (track == null || track.Index >= fresh.Count) continue;
                var arrangement = fresh[track.Index];
                Retime(arrangement, sync.TimeScale, sync.Offset);
                arrangement.Name = names[role];
                if (role == TabRole.Bass || arrangement.Type != RealGuitarArrangementType.Bass)
                    arrangement.Type = types[role];
                arrangements.Add(arrangement);
                result.Report.Add($"{names[role]}: \"{track.Name}\", {arrangement.GetEvents(1).Count} notes and chords.");
            }

            string linkPath = RealGuitarLink.GetPath(songFolder);
            string? existing = GuitarProLinking.ExistingSource(songFolder);
            if (existing != null && !string.Equals(existing, GuitarProLinking.ARRANGEMENT_FILE, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(linkPath, linkPath + ".before-tab", true);
                result.Report.Add($"The previous link (to {Path.GetFileName(existing)}) was kept as realguitar.json.before-tab.");
            }

            // The source isn't copied beside the song (a pack carries its own audio); its name is noted
            RealGuitarArrangementFile.Save(Path.Combine(songFolder, GuitarProLinking.ARRANGEMENT_FILE), arrangements,
                Path.GetFileName(loaded.Path.TrimEnd('\\', '/')));
            var link = new RealGuitarLink
            {
                SongFolder = songFolder,
                Source = GuitarProLinking.ARRANGEMENT_FILE,
                Guitar = arrangements.Any(a => a.Name == "Lead") ? "Lead" : null,
                Rhythm = arrangements.Any(a => a.Name == "Rhythm") ? "Rhythm" : null,
                Bass = arrangements.Any(a => a.Name == "Bass") ? "Bass" : null,
                Offset = 0,
                AutoOffsetConfidence = Math.Round(sync.Confidence, 2),
            };
            link.Save();

            result.Saved = true;
            result.Report.Add("Saved. In YARG, rescan your songs, then pick Real Guitar / Real Bass for this song.");
            return result;
        }

        /// <summary>Moves every time in the arrangement onto the song's timeline: song = source × scale + offset.</summary>
        private static void Retime(RealGuitarArrangement a, double scale, double offset)
        {
            double T(double t) => t * scale + offset;
            foreach (var beat in a.Beats) beat.Time = T(beat.Time);
            foreach (var section in a.Sections) section.Time = T(section.Time);
            foreach (var phrase in a.Phrases)
            {
                phrase.StartTime = T(phrase.StartTime);
                phrase.EndTime = T(phrase.EndTime);
                foreach (var level in phrase.Levels)
                {
                    foreach (var ev in level)
                    {
                        ev.Time = T(ev.Time);
                        ev.Sustain *= scale;
                        if (ev.HandShapeEnd > 0) ev.HandShapeEnd = T(ev.HandShapeEnd);
                    }
                }
            }
            a.SongLength = T(a.SongLength);
        }
    }
}
