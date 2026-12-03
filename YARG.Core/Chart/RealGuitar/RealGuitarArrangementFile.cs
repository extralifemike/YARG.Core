using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YARG.Core.Chart.RealGuitar
{
    /// <summary>
    /// Real guitar arrangements saved as JSON, already timed to a YARG song (made by the Guitar Pro Linker from
    /// a tab). A song folder's realguitar.json names one of these as its source.
    /// </summary>
    public static class RealGuitarArrangementFile
    {
        public const string FORMAT = "yarg-realguitar";
        public const int VERSION = 1;

        public static bool IsArrangementFile(string path) =>
            string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The file a saved chart was made from (its name as saved), read from the start of the file so the whole
        /// chart isn't loaded. Null if it can't be read.
        /// </summary>
        public static string? ReadSource(string path)
        {
            try
            {
                using var reader = new StreamReader(path);
                var buffer = new char[4096];
                int count = reader.ReadBlock(buffer, 0, buffer.Length);
                var match = Regex.Match(new string(buffer, 0, count), "\"source\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
                return match.Success ? Regex.Unescape(match.Groups[1].Value) : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Whether a chart was made from a Guitar Pro tab (otherwise it's one of the other charts).</summary>
        public static bool IsGuitarProSource(string? source) =>
            source != null && Regex.IsMatch(Path.GetExtension(source), @"^\.gp[x345]?$", RegexOptions.IgnoreCase);

        public static void Save(string path, IReadOnlyList<RealGuitarArrangement> arrangements, string source)
        {
            var list = new JArray();
            foreach (var a in arrangements)
                list.Add(Write(a));

            var root = new JObject
            {
                ["format"] = FORMAT,
                ["version"] = VERSION,
                ["source"] = source,
                ["arrangements"] = list,
            };
            File.WriteAllText(path, root.ToString(Formatting.None));
        }

        public static List<RealGuitarArrangement> Load(string path)
        {
            var root = JObject.Parse(File.ReadAllText(path));
            if ((string?) root["format"] != FORMAT)
                throw new InvalidDataException($"{path} isn't a real guitar arrangement file.");
            if (((int?) root["version"] ?? 0) > VERSION)
                throw new InvalidDataException($"{path} was made by a newer version; update the game.");

            var arrangements = new List<RealGuitarArrangement>();
            foreach (var item in (JArray?) root["arrangements"] ?? new JArray())
                arrangements.Add(Read((JObject) item));
            return arrangements;
        }

        private static JObject Write(RealGuitarArrangement a)
        {
            var phrases = new JArray();
            foreach (var phrase in a.Phrases)
            {
                var levels = new JArray();
                foreach (var level in phrase.Levels)
                {
                    var events = new JArray();
                    foreach (var ev in level)
                        events.Add(WriteEvent(ev));
                    levels.Add(events);
                }
                phrases.Add(new JObject
                {
                    ["name"] = phrase.Name,
                    ["start"] = Round(phrase.StartTime),
                    ["end"] = Round(phrase.EndTime),
                    ["solo"] = phrase.IsSolo,
                    ["levels"] = levels,
                });
            }

            var beats = new JArray();
            foreach (var beat in a.Beats)
                beats.Add(new JArray(Round(beat.Time), beat.IsMeasureStart ? 1 : 0));
            var sections = new JArray();
            foreach (var section in a.Sections)
                sections.Add(new JObject { ["name"] = section.Name, ["time"] = Round(section.Time) });

            return new JObject
            {
                ["name"] = a.Name,
                ["type"] = a.Type.ToString(),
                ["song"] = a.SongName,
                ["artist"] = a.ArtistName,
                ["length"] = Round(a.SongLength),
                ["strings"] = a.StringCount,
                ["tuning"] = new JArray(a.TuningOffsets),
                ["cents"] = a.CentOffset,
                ["capo"] = a.Capo,
                ["beats"] = beats,
                ["sections"] = sections,
                ["phrases"] = phrases,
            };
        }

        private static JObject WriteEvent(RealGuitarEvent ev)
        {
            var notes = new JArray();
            foreach (var n in ev.Notes)
            {
                var note = new JObject { ["s"] = n.String, ["f"] = n.Fret };
                if (n.Techniques != RealGuitarTechnique.None) note["t"] = (uint) n.Techniques;
                if (n.SlideToFret >= 0) note["slide"] = n.SlideToFret;
                if (n.BendSteps > 0) note["bend"] = Math.Round(n.BendSteps, 2);
                notes.Add(note);
            }
            var e = new JObject { ["t"] = Round(ev.Time), ["n"] = notes };
            if (ev.Sustain > 0) e["sus"] = Round(ev.Sustain);
            if (!string.IsNullOrEmpty(ev.ChordName)) e["chord"] = ev.ChordName;
            if (ev.IsArpeggio) e["arp"] = true;
            if (ev.AnchorFret > 0) e["anchor"] = new JArray(ev.AnchorFret, ev.AnchorWidth);
            if (ev.HandShapeEnd > 0) e["shapeEnd"] = Round(ev.HandShapeEnd);
            return e;
        }

        private static RealGuitarArrangement Read(JObject o)
        {
            var a = new RealGuitarArrangement
            {
                Name = (string?) o["name"] ?? "Lead",
                Type = Enum.TryParse<RealGuitarArrangementType>((string?) o["type"], true, out var type)
                    ? type : RealGuitarArrangementType.Lead,
                SongName = (string?) o["song"] ?? string.Empty,
                ArtistName = (string?) o["artist"] ?? string.Empty,
                SongLength = (double?) o["length"] ?? 0,
                StringCount = (int?) o["strings"] ?? 6,
                CentOffset = (double?) o["cents"] ?? 0,
                Capo = (int?) o["capo"] ?? 0,
            };
            if (o["tuning"] is JArray tuning)
            {
                for (int i = 0; i < Math.Min(6, tuning.Count); i++)
                    a.TuningOffsets[i] = (int) tuning[i];
            }
            foreach (var beat in (JArray?) o["beats"] ?? new JArray())
                a.Beats.Add(new RealGuitarBeat { Time = (double) beat[0]!, IsMeasureStart = (int) beat[1]! != 0 });
            foreach (var section in (JArray?) o["sections"] ?? new JArray())
                a.Sections.Add(new RealGuitarSection { Name = (string?) section["name"] ?? string.Empty, Time = (double?) section["time"] ?? 0 });

            foreach (var p in (JArray?) o["phrases"] ?? new JArray())
            {
                var phrase = new RealGuitarPhrase
                {
                    Name = (string?) p["name"] ?? string.Empty,
                    StartTime = (double?) p["start"] ?? 0,
                    EndTime = (double?) p["end"] ?? 0,
                    IsSolo = (bool?) p["solo"] ?? false,
                };
                foreach (var level in (JArray?) p["levels"] ?? new JArray())
                {
                    var events = new List<RealGuitarEvent>();
                    foreach (var e in (JArray) level)
                        events.Add(ReadEvent((JObject) e));
                    phrase.Levels.Add(events);
                }
                a.Phrases.Add(phrase);
            }
            return a;
        }

        private static RealGuitarEvent ReadEvent(JObject e)
        {
            var ev = new RealGuitarEvent
            {
                Time = (double?) e["t"] ?? 0,
                Sustain = (double?) e["sus"] ?? 0,
                ChordName = (string?) e["chord"] ?? string.Empty,
                IsArpeggio = (bool?) e["arp"] ?? false,
                HandShapeEnd = (double?) e["shapeEnd"] ?? 0,
            };
            if (e["anchor"] is JArray anchor && anchor.Count == 2)
            {
                ev.AnchorFret = (int) anchor[0];
                ev.AnchorWidth = (int) anchor[1];
            }
            foreach (var n in (JArray?) e["n"] ?? new JArray())
            {
                ev.Notes.Add(new RealGuitarNote
                {
                    String = (int?) n["s"] ?? 0,
                    Fret = (int?) n["f"] ?? 0,
                    Techniques = (RealGuitarTechnique) ((uint?) n["t"] ?? 0),
                    SlideToFret = (int?) n["slide"] ?? -1,
                    BendSteps = (float?) n["bend"] ?? 0,
                });
            }
            return ev;
        }

        private static double Round(double value) => Math.Round(value, 4);
    }
}
