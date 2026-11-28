using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace YARG.Core.Chart.RealGuitar.GuitarPro
{
    /// <summary>
    /// Reads Guitar Pro 6 (.gpx) and Guitar Pro 7/8 (.gp) files. Both hold the score as GPIF XML: GP7+ in a zip,
    /// GP6 in its own compressed container. The layout follows the format as documented by alphaTab.
    /// </summary>
    internal static class GpifReader
    {
        public static bool IsZip(byte[] data) => data.Length > 4 && data[0] == 'P' && data[1] == 'K';

        public static bool IsGpx(byte[] data) =>
            data.Length > 4 && data[0] == 'B' && data[1] == 'C' && data[2] == 'F' && (data[3] == 'Z' || data[3] == 'S');

        public static GpSong ReadZip(byte[] data)
        {
            using var archive = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
            var entry = archive.Entries.FirstOrDefault(e =>
                e.FullName.Replace('\\', '/').EndsWith("score.gpif", StringComparison.OrdinalIgnoreCase));
            if (entry == null)
                throw new InvalidDataException("This .gp file has no score in it.");
            using var stream = entry.Open();
            return Parse(XDocument.Load(stream));
        }

        public static GpSong ReadGpx(byte[] data)
        {
            byte[] fileSystem;
            string header = Encoding.ASCII.GetString(data, 0, 4);
            if (header == "BCFZ")
                fileSystem = Decompress(data);
            else
                fileSystem = data.Skip(4).ToArray();

            var score = ReadFile(fileSystem, "score.gpif");
            if (score == null)
                throw new InvalidDataException("This .gpx file has no score in it.");
            using var stream = new MemoryStream(score);
            return Parse(XDocument.Load(stream));
        }

        // ------------------------------------------------------------------------------------------------
        // GPX container

        /// <summary>Undoes GPX's bitwise LZ compression; the result has the BCFS header removed.</summary>
        private static byte[] Decompress(byte[] data)
        {
            var bits = new BitReader(data, 4);
            int expected = bits.ReadByte() | (bits.ReadByte() << 8) | (bits.ReadByte() << 16) | (bits.ReadByte() << 24);
            if (expected < 0 || expected > 256 * 1024 * 1024)
                throw new InvalidDataException("The .gpx file is damaged.");

            var output = new List<byte>(expected);
            try
            {
                while (output.Count < expected)
                {
                    if (bits.ReadBits(1) == 1)
                    {
                        int wordSize = bits.ReadBits(4);
                        int offset = bits.ReadBitsReversed(wordSize);
                        int size = bits.ReadBitsReversed(wordSize);
                        int source = output.Count - offset;
                        int count = Math.Min(offset, size);
                        if (source < 0)
                            throw new InvalidDataException("The .gpx file is damaged.");
                        for (int i = 0; i < count; i++)
                            output.Add(output[source + i]);
                    }
                    else
                    {
                        int size = bits.ReadBitsReversed(2);
                        for (int i = 0; i < size; i++)
                            output.Add((byte) bits.ReadByte());
                    }
                }
            }
            catch (EndOfStreamException)
            {
                // Ran out of input: use what we have
            }

            return output.Count > 4 ? output.Skip(4).ToArray() : Array.Empty<byte>();
        }

        private static int Int(byte[] data, int offset) =>
            data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24);

        private static byte[]? ReadFile(byte[] data, string wanted)
        {
            const int sector = 0x1000;
            int offset = sector;
            while (offset + 3 < data.Length)
            {
                if (Int(data, offset) == 2)
                {
                    int pointers = offset + 0x94;
                    var nameBytes = new List<byte>();
                    for (int i = 0; i < 127 && offset + 4 + i < data.Length && data[offset + 4 + i] != 0; i++)
                        nameBytes.Add(data[offset + 4 + i]);
                    string name = Encoding.ASCII.GetString(nameBytes.ToArray());
                    int size = Int(data, offset + 0x8C);

                    var file = new List<byte>();
                    for (int n = 0; pointers + 4 * n + 4 <= data.Length; n++)
                    {
                        int index = Int(data, pointers + 4 * n);
                        if (index == 0)
                            break;
                        int start = index * sector;
                        if (index < 0 || start >= data.Length)
                            break;
                        offset = Math.Max(offset, start);
                        for (int i = 0; i < sector && start + i < data.Length && file.Count < size; i++)
                            file.Add(data[start + i]);
                    }
                    if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase))
                        return file.ToArray();
                }
                offset += sector;
            }
            return null;
        }

        private sealed class BitReader
        {
            private readonly byte[] _data;
            private int _byte;
            private int _bit = 8;
            private int _current;

            public BitReader(byte[] data, int start)
            {
                _data = data;
                _byte = start;
            }

            public int ReadBit()
            {
                if (_bit >= 8)
                {
                    if (_byte >= _data.Length)
                        throw new EndOfStreamException();
                    _current = _data[_byte++];
                    _bit = 0;
                }
                int value = (_current >> (7 - _bit)) & 1;
                _bit++;
                return value;
            }

            public int ReadBits(int count)
            {
                int bits = 0;
                for (int i = count - 1; i >= 0; i--)
                    bits |= ReadBit() << i;
                return bits;
            }

            public int ReadBitsReversed(int count)
            {
                int bits = 0;
                for (int i = 0; i < count; i++)
                    bits |= ReadBit() << i;
                return bits;
            }

            public int ReadByte() => ReadBits(8);
        }

        // ------------------------------------------------------------------------------------------------
        // GPIF

        private static IEnumerable<XElement> Children(XElement? parent, string name) =>
            parent?.Elements().Where(e => e.Name.LocalName == name) ?? Enumerable.Empty<XElement>();

        private static XElement? Child(XElement? parent, string name) => Children(parent, name).FirstOrDefault();

        private static string Text(XElement? element) => element?.Value.Trim() ?? string.Empty;

        private static int ParseInt(string s, int fallback = 0) =>
            int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

        private static double ParseDouble(string s, double fallback = 0) =>
            double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;

        private static string[] Split(string s) =>
            s.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

        private static Dictionary<string, XElement> ById(XElement root, string container, string item)
        {
            var map = new Dictionary<string, XElement>();
            foreach (var element in Children(Child(root, container), item))
            {
                string? id = element.Attribute("id")?.Value;
                if (id != null)
                    map[id] = element;
            }
            return map;
        }

        /// <summary>A property in a Properties list: &lt;Property name="..."&gt;.</summary>
        private static XElement? Property(XElement? parent, string name) =>
            Children(Child(parent, "Properties"), "Property").FirstOrDefault(p => p.Attribute("name")?.Value == name);

        private static GpSong Parse(XDocument document)
        {
            var root = document.Root ?? throw new InvalidDataException("The score is empty.");
            var song = new GpSong();

            var score = Child(root, "Score");
            song.Title = Text(Child(score, "Title"));
            song.Artist = Text(Child(score, "Artist"));
            song.Album = Text(Child(score, "Album"));

            var rhythms = ById(root, "Rhythms", "Rhythm");
            var notes = ById(root, "Notes", "Note");
            var beats = ById(root, "Beats", "Beat");
            var voices = ById(root, "Voices", "Voice");
            var bars = ById(root, "Bars", "Bar");

            // Tracks
            foreach (var trackElement in Children(Child(root, "Tracks"), "Track"))
                song.Tracks.Add(ParseTrack(trackElement));

            // Master bars
            var barIds = new List<string[]>();
            foreach (var masterBarElement in Children(Child(root, "MasterBars"), "MasterBar"))
            {
                var masterBar = new GpMasterBar();
                var time = Text(Child(masterBarElement, "Time")).Split('/');
                if (time.Length == 2)
                {
                    masterBar.Numerator = Math.Max(1, ParseInt(time[0], 4));
                    masterBar.Denominator = Math.Max(1, ParseInt(time[1], 4));
                }
                var repeat = Child(masterBarElement, "Repeat");
                if (repeat != null)
                {
                    masterBar.RepeatStart = string.Equals(repeat.Attribute("start")?.Value, "true", StringComparison.OrdinalIgnoreCase);
                    if (string.Equals(repeat.Attribute("end")?.Value, "true", StringComparison.OrdinalIgnoreCase))
                        masterBar.RepeatCount = Math.Max(1, ParseInt(repeat.Attribute("count")?.Value ?? "2", 2));
                }
                foreach (var ending in Split(Text(Child(masterBarElement, "AlternateEndings"))))
                {
                    int n = ParseInt(ending);
                    if (n > 0 && n < 31)
                        masterBar.AlternateEndings |= 1 << (n - 1);
                }
                var section = Child(masterBarElement, "Section");
                if (section != null)
                {
                    string text = Text(Child(section, "Text"));
                    masterBar.Marker = text.Length > 0 ? text : Text(Child(section, "Letter"));
                }
                barIds.Add(Split(Text(Child(masterBarElement, "Bars"))));
                song.MasterBars.Add(masterBar);
            }

            // Tempo
            foreach (var automation in Children(Child(Child(root, "MasterTrack"), "Automations"), "Automation"))
            {
                if (Text(Child(automation, "Type")) != "Tempo")
                    continue;
                int barIndex = ParseInt(Text(Child(automation, "Bar")));
                double ratio = ParseDouble(Text(Child(automation, "Position")));
                var value = Split(Text(Child(automation, "Value")));
                if (value.Length == 0)
                    continue;
                double bpm = ParseDouble(value[0]);
                int reference = value.Length > 1 ? ParseInt(value[1], 2) : 2;
                // Tempo in reference beats: 1 eighth, 2 quarter, 3 dotted quarter, 4 half, 5 dotted half
                double quarterBpm = bpm * reference switch { 1 => 0.5, 3 => 1.5, 4 => 2, 5 => 3, _ => 1 };
                if (barIndex == 0 && ratio <= 0)
                    song.Tempo = quarterBpm;
                if (barIndex >= 0 && barIndex < song.MasterBars.Count)
                {
                    var bar = song.MasterBars[barIndex];
                    bar.TempoChanges.Add((ratio * bar.Length, quarterBpm));
                }
            }

            // Bars → voices → beats → notes
            for (int m = 0; m < song.MasterBars.Count; m++)
            {
                for (int t = 0; t < song.Tracks.Count; t++)
                {
                    var bar = new GpBar();
                    song.Tracks[t].Bars.Add(bar);
                    if (t >= barIds[m].Length || !bars.TryGetValue(barIds[m][t], out var barElement))
                        continue;

                    var voiceIds = Split(Text(Child(barElement, "Voices")));
                    for (int v = 0; v < voiceIds.Length; v++)
                    {
                        if (voiceIds[v] == "-1" || !voices.TryGetValue(voiceIds[v], out var voiceElement))
                            continue;
                        double position = 0;
                        foreach (var beatId in Split(Text(Child(voiceElement, "Beats"))))
                        {
                            if (!beats.TryGetValue(beatId, out var beatElement))
                                continue;
                            var beat = ParseBeat(beatElement, rhythms, notes, song.Tracks[t]);
                            beat.Start = position;
                            beat.Voice = v;
                            // Grace notes take no time in the bar
                            if (Child(beatElement, "GraceNotes") != null)
                                continue;
                            position += beat.Duration;
                            if (beat.Notes.Count > 0)
                                bar.Beats.Add(beat);
                        }
                    }
                }
            }

            return song;
        }

        private static GpTrack ParseTrack(XElement element)
        {
            var track = new GpTrack { Name = Text(Child(element, "Name")) };

            // GP7+ keeps tuning and capo per staff, GP6 per track
            var staff = Child(Child(element, "Staves"), "Staff");
            var tuning = Property(staff, "Tuning") ?? Property(element, "Tuning");
            var capo = Property(staff, "CapoFret") ?? Property(element, "CapoFret");

            var pitches = Split(Text(Child(tuning, "Pitches")));
            track.Tuning = pitches.Select(p => ParseInt(p)).ToArray(); // lowest string first
            track.Capo = Math.Max(0, ParseInt(Text(Child(capo, "Fret"))));

            string instrumentType = Text(Child(Child(element, "InstrumentSet"), "Type"));
            track.IsPercussion = track.Tuning.Length == 0 ||
                instrumentType.IndexOf("drum", StringComparison.OrdinalIgnoreCase) >= 0;
            return track;
        }

        private static GpBeat ParseBeat(XElement element, Dictionary<string, XElement> rhythms,
            Dictionary<string, XElement> notes, GpTrack track)
        {
            var beat = new GpBeat();

            string rhythmRef = Child(element, "Rhythm")?.Attribute("ref")?.Value ?? string.Empty;
            beat.Duration = rhythms.TryGetValue(rhythmRef, out var rhythm) ? RhythmLength(rhythm) : 1;

            string chord = Text(Child(element, "Chord"));
            if (chord.Length > 0)
                beat.ChordName = chord; // an id into the track's chord list; only used as a label

            foreach (var property in Children(Child(element, "Properties"), "Property"))
            {
                switch (property.Attribute("name")?.Value)
                {
                    case "Slapped": beat.Slap = true; break;
                    case "Popped": beat.Pop = true; break;
                }
            }

            foreach (var noteId in Split(Text(Child(element, "Notes"))))
            {
                if (notes.TryGetValue(noteId, out var noteElement))
                {
                    var note = ParseNote(noteElement);
                    if (note.String >= 0 && note.String < Math.Max(1, track.StringCount))
                        beat.Notes.Add(note);
                }
            }
            return beat;
        }

        private static double RhythmLength(XElement rhythm)
        {
            double quarters = Text(Child(rhythm, "NoteValue")) switch
            {
                "Long" => 16,
                "DoubleWhole" => 8,
                "Whole" => 4,
                "Half" => 2,
                "Quarter" => 1,
                "Eighth" => 0.5,
                "16th" => 0.25,
                "32nd" => 0.125,
                "64th" => 0.0625,
                "128th" => 0.03125,
                "256th" => 0.015625,
                _ => 1,
            };

            int dots = ParseInt(Child(rhythm, "AugmentationDot")?.Attribute("count")?.Value ?? "0");
            double add = quarters / 2;
            for (int i = 0; i < dots; i++)
            {
                quarters += add;
                add /= 2;
            }

            var tuplet = Child(rhythm, "PrimaryTuplet");
            if (tuplet != null)
            {
                int num = ParseInt(tuplet.Attribute("num")?.Value ?? "1", 1);
                int den = ParseInt(tuplet.Attribute("den")?.Value ?? "1", 1);
                if (num > 0 && den > 0)
                    quarters *= den / (double) num;
            }
            return quarters;
        }

        private static GpNote ParseNote(XElement element)
        {
            var note = new GpNote { String = -1 };

            var tie = Child(element, "Tie");
            note.TieDestination = string.Equals(tie?.Attribute("destination")?.Value, "true", StringComparison.OrdinalIgnoreCase);
            note.LetRing = Child(element, "LetRing") != null;
            note.Vibrato = Child(element, "Vibrato") != null;
            note.Ghost = Text(Child(element, "AntiAccent")).Equals("normal", StringComparison.OrdinalIgnoreCase);
            int accent = ParseInt(Text(Child(element, "Accent")));
            note.Accent = (accent & (0x04 | 0x08)) != 0;

            double bend = 0;
            foreach (var property in Children(Child(element, "Properties"), "Property"))
            {
                switch (property.Attribute("name")?.Value)
                {
                    case "String":
                        note.String = ParseInt(Text(Child(property, "String")), -1); // 0 = lowest
                        break;
                    case "Fret":
                        note.Fret = Math.Max(0, ParseInt(Text(Child(property, "Fret"))));
                        break;
                    case "Muted":
                        note.Dead = Child(property, "Enable") != null;
                        break;
                    case "PalmMuted":
                        note.PalmMute = Child(property, "Enable") != null;
                        break;
                    case "HopoOrigin":
                        note.HopoOrigin = Child(property, "Enable") != null;
                        break;
                    case "Tapped":
                    case "LeftHandTapped":
                        note.Tapped = true;
                        break;
                    case "HarmonicType":
                        string type = Text(Child(property, "HType")).ToLowerInvariant();
                        if (type == "natural") note.NaturalHarmonic = true;
                        else if (type == "pinch") note.PinchHarmonic = true;
                        else if (type.Length > 0 && type != "noharmonic") note.ArtificialHarmonic = true;
                        break;
                    case "BendOriginValue":
                    case "BendMiddleValue":
                    case "BendDestinationValue":
                        bend = Math.Max(bend, ParseDouble(Text(Child(property, "Float"))));
                        break;
                    case "Slide":
                        int flags = ParseInt(Text(Child(property, "Flags")));
                        note.Slide = (GpSlide) (flags & 0x3F);
                        break;
                }
            }
            note.BendSemitones = bend / 50.0; // stored in hundredths of a tone
            return note;
        }
    }
}
