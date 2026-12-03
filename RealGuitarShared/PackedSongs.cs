using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Melanchall.DryWetMidi.Core;
using YARG.Core;
using YARG.Core.Chart;
using YARG.Core.Chart.RealGuitar;
using YARG.Core.IO;

namespace RealGuitarShared
{
    /// <summary>
    /// Single-file songs: Clone Hero .sng packages and Rock Band CON packages (shown by Windows as "SNG File" and
    /// "File"). They're read in place and never unpacked. Because a chart can't go inside them, their Real Guitar
    /// link lives in a companion folder beside the file (see <see cref="RealGuitarLink.SngLinkFolder"/> and
    /// <see cref="RealGuitarLink.ConLinkFolder"/>), which is the same place YARG looks.
    /// </summary>
    public static class PackedSongs
    {
        private const string SONGS_DTA = "songs/songs.dta";
        private static readonly string[] ChartNames = { "notes.mid", "notes.midi", "notes.chart" };

        public static bool IsSngFile(string path) => path.EndsWith(".sng", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Whether a file could be a CON package. Rock Band CONs have no file extension (Windows calls them "File");
        /// the header is checked when the file is read.
        /// </summary>
        public static bool MightBeCon(string path)
        {
            string ext = Path.GetExtension(path);
            return ext.Length == 0 || ext.Equals(".con", StringComparison.OrdinalIgnoreCase);
        }

        // ------------------------------------------------------------------------------------------------
        // Reading the song list

        /// <summary>Reads a .sng file's song info. Null if it isn't a usable .sng.</summary>
        public static SongFolder? ReadSng(string sngPath)
        {
            try
            {
                var index = SngUnpacker.ReadIndex(sngPath);
                var song = new SongFolder
                {
                    Kind = SongKind.Sng,
                    SourceFile = sngPath,
                    Path = RealGuitarLink.SngLinkFolder(sngPath),
                    HasChart = index.Files.Any(f => ChartNames.Contains(f.Name, StringComparer.OrdinalIgnoreCase)),
                };
                index.Metadata.TryGetValue("name", out string? title);
                index.Metadata.TryGetValue("artist", out string? artist);
                index.Metadata.TryGetValue("charter", out string? charter);
                if (string.IsNullOrEmpty(charter))
                    index.Metadata.TryGetValue("frets", out charter);
                song.Title = SongLibrary.StripTags(title ?? string.Empty);
                song.Artist = SongLibrary.StripTags(artist ?? string.Empty);
                song.Charter = SongLibrary.StripTags(charter ?? string.Empty);
                if (index.Metadata.TryGetValue("song_length", out string? length) &&
                    double.TryParse(length, NumberStyles.Float, CultureInfo.InvariantCulture, out double ms))
                {
                    song.LengthSeconds = ms / 1000.0;
                }
                if (song.Title.Length == 0)
                    song.Title = System.IO.Path.GetFileNameWithoutExtension(sngPath);
                return song;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Reads every song in a CON package. Empty if it isn't a CON package.</summary>
        public static List<SongFolder> ReadCon(string conPath)
        {
            var songs = new List<SongFolder>();
            try
            {
                using var stream = new FileStream(conPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
                var listings = CONFile.TryParseListings(conPath, stream);
                if (listings == null || !listings.FindListing(SONGS_DTA, out var dtaListing))
                    return songs;

                foreach (var (name, dta) in ReadDta(stream, dtaListing))
                {
                    if (string.IsNullOrEmpty(dta.Location))
                        continue;
                    songs.Add(new SongFolder
                    {
                        Kind = SongKind.Con,
                        SourceFile = conPath,
                        ConSongName = name,
                        Path = RealGuitarLink.ConLinkFolder(conPath, name),
                        Title = dta.Title.Length > 0 ? dta.Title : name,
                        Artist = dta.Artist,
                        Charter = dta.Charter,
                        LengthSeconds = dta.LengthMs / 1000.0,
                        HasChart = listings.FindListing(dta.Location + ".mid", out _),
                    });
                }
            }
            catch (Exception)
            {
                // Not a CON package, or one YARG couldn't read either
            }
            return songs;
        }

        private sealed class DtaInfo
        {
            public string Title = string.Empty;
            public string Artist = string.Empty;
            public string Charter = string.Empty;
            public string? Location;
            public long LengthMs;
        }

        /// <summary>Each song in songs.dta, by its node name (the name YARG keys the song by).</summary>
        private static List<(string Name, DtaInfo Info)> ReadDta(Stream stream, CONFileListing dtaListing)
        {
            var result = new List<(string, DtaInfo)>();
            using var data = CONFileStream.LoadFile(stream, dtaListing);
            var container = YARGDTAReader.Create(data);
            while (YARGDTAReader.StartNode(ref container))
            {
                string name = YARGDTAReader.GetNameOfNode(ref container, true);
                var dta = DTAEntry.Create(name, container);
                var encoding = dta.MetadataEncoding ?? YARGTextReader.Latin1;
                result.Add((name, new DtaInfo
                {
                    // Decoded now: the text points into the dta's bytes, which are freed when this returns
                    Title = dta.Name.HasValue ? SongLibrary.StripTags(dta.Name.Value.GetString(encoding)) : string.Empty,
                    Artist = dta.Artist.HasValue ? SongLibrary.StripTags(dta.Artist.Value.GetString(encoding)) : string.Empty,
                    Charter = dta.Charter.HasValue ? SongLibrary.StripTags(dta.Charter.Value.GetString(encoding)) : string.Empty,
                    Location = dta.Location,
                    LengthMs = dta.SongLength ?? 0,
                }));
                YARGDTAReader.EndNode(ref container);
            }
            return result;
        }

        // ------------------------------------------------------------------------------------------------
        // Loading a song's own chart (for lining a Real Guitar chart up with it)

        /// <summary>
        /// Loads the chart of the song whose Real Guitar link lives in <paramref name="linkFolder"/>: a song folder's
        /// notes.mid / notes.chart, or the chart inside the .sng or CON package the companion folder belongs to.
        /// </summary>
        /// <returns>The chart, or null with <paramref name="problem"/> saying why.</returns>
        public static SongChart? LoadChart(string linkFolder, out string problem)
        {
            problem = string.Empty;
            try
            {
                string? chartPath = GuitarProLinking.FindChart(linkFolder);
                if (chartPath != null)
                    return SongChart.FromFile(ParseSettings.Default, chartPath);

                string folder = linkFolder.TrimEnd('\\', '/');

                // A .sng file's companion folder: Song.sng.realguitar
                if (folder.EndsWith(RealGuitarLink.COMPANION_SUFFIX, StringComparison.OrdinalIgnoreCase))
                {
                    string sngPath = folder.Substring(0, folder.Length - RealGuitarLink.COMPANION_SUFFIX.Length);
                    if (File.Exists(sngPath) && IsSngFile(sngPath))
                        return LoadSngChart(sngPath, out problem);
                }

                // A CON package's companion folder: Pack.realguitar\<song>
                string? parent = System.IO.Path.GetDirectoryName(folder);
                if (parent != null && parent.EndsWith(RealGuitarLink.COMPANION_SUFFIX, StringComparison.OrdinalIgnoreCase))
                {
                    string conPath = parent.Substring(0, parent.Length - RealGuitarLink.COMPANION_SUFFIX.Length);
                    if (File.Exists(conPath))
                        return LoadConChart(conPath, System.IO.Path.GetFileName(folder), out problem);
                }

                problem = "This song has no notes.mid or notes.chart.";
                return null;
            }
            catch (Exception ex)
            {
                problem = $"Couldn't read the song's chart: {ex.Message}";
                return null;
            }
        }

        private static SongChart? LoadSngChart(string sngPath, out string problem)
        {
            problem = string.Empty;
            var index = SngUnpacker.ReadIndex(sngPath);
            var entry = ChartNames
                .Select(n => index.Files.FirstOrDefault(f => f.Name.Equals(n, StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault(f => f.Name != null);
            if (entry.Name == null)
            {
                problem = $"{System.IO.Path.GetFileName(sngPath)} has no notes.mid or notes.chart inside.";
                return null;
            }

            // The chart reader works from a file, and goes by its name (.mid or .chart)
            string temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "GuitarProLinker", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                string chartPath = System.IO.Path.Combine(temp, entry.Name.ToLowerInvariant());
                File.WriteAllBytes(chartPath, SngUnpacker.ReadFile(sngPath, index, entry));
                return SongChart.FromFile(ParseSettings.Default, chartPath);
            }
            finally
            {
                try { Directory.Delete(temp, true); } catch (Exception) { }
            }
        }

        private static SongChart? LoadConChart(string conPath, string folderName, out string problem)
        {
            problem = string.Empty;
            using var stream = new FileStream(conPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            var listings = CONFile.TryParseListings(conPath, stream);
            if (listings == null || !listings.FindListing(SONGS_DTA, out var dtaListing))
            {
                problem = $"{System.IO.Path.GetFileName(conPath)} isn't a readable CON package.";
                return null;
            }

            var song = ReadDta(stream, dtaListing)
                .FirstOrDefault(s => RealGuitarLink.SafeFolderName(s.Name).Equals(folderName, StringComparison.OrdinalIgnoreCase));
            if (song.Info?.Location == null || !listings.FindListing(song.Info.Location + ".mid", out var midiListing))
            {
                problem = $"Couldn't find the song \"{folderName}\" in {System.IO.Path.GetFileName(conPath)}.";
                return null;
            }

            // Read the same way YARG reads a CON song's MIDI (always Latin-1, four-lane drums)
            using var bytes = CONFileStream.LoadFile(stream, midiListing);
            using var midiStream = new MemoryStream(bytes.ReadOnlySpan.ToArray());
            var midi = MidiFile.Read(midiStream, MidiSettingsLatin1.Instance);
            var settings = ParseSettings.Default;
            settings.DrumsType = DrumsType.FourLane;
            settings.ChordHopoCancellation = true;
            return SongChart.FromMidi(in settings, midi);
        }
    }
}
