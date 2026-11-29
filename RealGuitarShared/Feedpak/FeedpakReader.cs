using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YARG.Core.Chart.RealGuitar.Feedpak
{
    /// <summary>
    /// Reads the guitar and bass arrangements of a feedpak (feedBack's open chart format, spec CC0:
    /// github.com/got-feedBack/feedpak-spec), as a .feedpak zip or a my-song.feedpak/ folder.
    /// Times stay in seconds from the start of the pack's own audio.
    /// </summary>
    public static class FeedpakReader
    {
        public const string EXTENSION = ".feedpak";

        public static bool LooksLikeFeedpak(string path) =>
            path.EndsWith(EXTENSION, StringComparison.OrdinalIgnoreCase) &&
            (File.Exists(path) || File.Exists(Path.Combine(path, "manifest.yaml")));

        /// <summary>Song title and artist from the manifest, for matching it with a song.</summary>
        public sealed class Info
        {
            public string Title = string.Empty;
            public string Artist = string.Empty;
            public double Duration;
        }

        public static List<RealGuitarArrangement> Load(string path, List<string> warnings, out Info info)
        {
            using var pack = Open(path);
            var manifest = FeedpakYaml.Parse(pack.ReadText("manifest.yaml")) as Dictionary<string, object?>
                ?? throw new InvalidDataException("This feedpak's manifest.yaml couldn't be read.");

            info = new Info
            {
                Title = FeedpakYaml.GetString(manifest, "title"),
                Artist = FeedpakYaml.GetString(manifest, "artist"),
                Duration = FeedpakYaml.GetDouble(manifest, "duration"),
            };

            // Song-wide beats and sections: song_timeline.json first, else the first arrangement that has them
            JObject? timeline = null;
            string timelinePath = FeedpakYaml.GetString(manifest, "song_timeline");
            if (timelinePath.Length > 0 && pack.Exists(timelinePath))
                timeline = ParseJson(pack.ReadText(timelinePath));

            var arrangements = new List<RealGuitarArrangement>();
            foreach (var entryObject in FeedpakYaml.GetList(manifest, "arrangements"))
            {
                if (entryObject is not Dictionary<string, object?> entry) continue;
                string id = FeedpakYaml.GetString(entry, "id");
                string name = FeedpakYaml.GetString(entry, "name", id);
                string type = FeedpakYaml.GetString(entry, "type").ToLowerInvariant();
                string file = FeedpakYaml.GetString(entry, "file");

                if (type == "drums" || file.Length == 0) continue; // drum parts and notation-only parts
                if (type.Length > 0 && type != "guitar" && type != "bass")
                {
                    warnings.Add($"{name}: a {type} part, not guitar or bass; skipped.");
                    continue;
                }
                if (!pack.Exists(file))
                {
                    warnings.Add($"{name}: its file {file} is missing from the pack; skipped.");
                    continue;
                }

                var json = ParseJson(pack.ReadText(file));
                timeline ??= json["beats"] != null || json["sections"] != null ? json : null;

                int[] tuning = FeedpakYaml.GetIntArray(entry, "tuning") ?? ReadIntArray(json["tuning"]) ?? new int[6];
                if (tuning.Length > 6)
                {
                    warnings.Add($"{name}: a {tuning.Length}-string part; extended-range guitars aren't supported yet, skipped.");
                    continue;
                }

                bool isBass = type == "bass" || tuning.Length < 6 || name.IndexOf("bass", StringComparison.OrdinalIgnoreCase) >= 0;
                var arrangement = new RealGuitarArrangement
                {
                    Name = name,
                    Type = isBass ? RealGuitarArrangementType.Bass : TypeFromName(name),
                    SongName = info.Title,
                    ArtistName = info.Artist,
                    SongLength = info.Duration,
                    StringCount = isBass ? Math.Min(Math.Max(tuning.Length, 4), 6) : 6,
                    Capo = (int) FeedpakYaml.GetDouble(entry, "capo", (double?) json["capo"] ?? 0),
                    CentOffset = FeedpakYaml.GetDouble(entry, "centOffset", (double?) json["centOffset"] ?? 0),
                };
                for (int s = 0; s < Math.Min(6, tuning.Length); s++)
                    arrangement.TuningOffsets[s] = tuning[s];

                ConvertNotes(json, arrangement, warnings);
                if (arrangement.Phrases.Count == 0 || arrangement.GetEvents(1).Count == 0)
                {
                    warnings.Add($"{name}: no notes; skipped.");
                    continue;
                }
                arrangements.Add(arrangement);
            }

            // Beats and sections belong to the song: every arrangement gets them
            if (timeline != null)
            {
                foreach (var arrangement in arrangements)
                    AddTimeline(timeline, arrangement);
            }

            arrangements.Sort((a, b) => a.Type.CompareTo(b.Type));
            return arrangements;
        }

        private static RealGuitarArrangementType TypeFromName(string name)
        {
            if (name.IndexOf("rhythm", StringComparison.OrdinalIgnoreCase) >= 0) return RealGuitarArrangementType.Rhythm;
            if (name.IndexOf("combo", StringComparison.OrdinalIgnoreCase) >= 0) return RealGuitarArrangementType.Combo;
            return RealGuitarArrangementType.Lead;
        }

        // ---- Arrangement JSON (spec §6) ---------------------------------------------------------

        private static void ConvertNotes(JObject json, RealGuitarArrangement arrangement, List<string> warnings)
        {
            var templates = json["templates"] as JArray ?? new JArray();
            var anchors = (json["anchors"] as JArray ?? new JArray())
                .Select(a => (Time: D(a, "time"), Fret: I(a, "fret"), Width: I(a, "width", 4)))
                .OrderBy(a => a.Time).ToList();
            var handShapes = (json["handshapes"] as JArray ?? new JArray())
                .Select(h => (Start: D(h, "start_time"), End: D(h, "end_time")))
                .OrderBy(h => h.Start).ToList();

            var events = new List<RealGuitarEvent>();
            foreach (var n in json["notes"] as JArray ?? new JArray())
            {
                var ev = new RealGuitarEvent { Time = D(n, "t"), Sustain = D(n, "sus") };
                ev.Notes.Add(ConvertNote(n));
                events.Add(ev);
            }
            foreach (var c in json["chords"] as JArray ?? new JArray())
            {
                var ev = new RealGuitarEvent { Time = D(c, "t") };
                int id = I(c, "id", -1);
                if (id >= 0 && id < templates.Count)
                {
                    var template = templates[id];
                    ev.ChordName = (string?) template["displayName"] ?? (string?) template["name"] ?? string.Empty;
                    ev.IsArpeggio = (bool?) template["arp"] ?? false;
                }
                foreach (var cn in c["notes"] as JArray ?? new JArray())
                {
                    ev.Notes.Add(ConvertNote(cn));
                    ev.Sustain = Math.Max(ev.Sustain, D(cn, "sus"));
                }
                if (ev.Notes.Count > 0) events.Add(ev);
            }

            int dropped = 0;
            foreach (var ev in events)
                dropped += ev.Notes.RemoveAll(n => n.String < 0 || n.String >= arrangement.StringCount);
            events.RemoveAll(e => e.Notes.Count == 0);
            if (dropped > 0)
                warnings.Add($"{arrangement.Name}: {dropped} notes on strings this part doesn't have were left out.");

            events.Sort((a, b) => a.Time.CompareTo(b.Time));
            MarkLinkedNotes(events);

            // Where the hand sits, and how long a chord shape is held
            int anchorIndex = -1;
            foreach (var ev in events)
            {
                while (anchorIndex + 1 < anchors.Count && anchors[anchorIndex + 1].Time <= ev.Time + 0.002) anchorIndex++;
                if (anchorIndex >= 0)
                {
                    ev.AnchorFret = Math.Max(0, anchors[anchorIndex].Fret);
                    ev.AnchorWidth = Math.Max(0, anchors[anchorIndex].Width);
                }
                if (ev.IsChord)
                {
                    foreach (var shape in handShapes)
                    {
                        if (shape.Start > ev.Time + 0.002) break;
                        if (shape.End > ev.Time + 0.002) { ev.HandShapeEnd = shape.End; break; }
                    }
                }
            }

            // One full-difficulty phrase per section (or one for the song)
            var phrase = new RealGuitarPhrase
            {
                Name = arrangement.Name,
                StartTime = 0,
                EndTime = Math.Max(arrangement.SongLength, events.Count > 0 ? events[^1].Time + events[^1].Sustain + 1 : 0),
            };
            phrase.Levels.Add(events);
            arrangement.Phrases.Add(phrase);
        }

        private static RealGuitarNote ConvertNote(JToken n)
        {
            var t = RealGuitarTechnique.None;
            if (B(n, "ho")) t |= RealGuitarTechnique.HammerOn;
            if (B(n, "po")) t |= RealGuitarTechnique.PullOff;
            if (B(n, "tp")) t |= RealGuitarTechnique.Tap;
            if (B(n, "vb")) t |= RealGuitarTechnique.Vibrato;
            if (B(n, "pm")) t |= RealGuitarTechnique.PalmMute;
            if (B(n, "fhm") || B(n, "mt")) t |= RealGuitarTechnique.FretHandMute;
            if (B(n, "hm")) t |= RealGuitarTechnique.Harmonic;
            if (B(n, "hp")) t |= RealGuitarTechnique.PinchHarmonic;
            if (B(n, "tr")) t |= RealGuitarTechnique.Tremolo;
            if (B(n, "ac")) t |= RealGuitarTechnique.Accent;
            if (B(n, "slp")) t |= RealGuitarTechnique.Slap;
            if (B(n, "plk")) t |= RealGuitarTechnique.Pop;
            if (B(n, "ig")) t |= RealGuitarTechnique.Ignore;

            int slide = I(n, "sl", -1), unpitched = I(n, "slu", -1);
            if (slide >= 0) t |= RealGuitarTechnique.Slide;
            else if (unpitched >= 0) t |= RealGuitarTechnique.UnpitchedSlide;

            double bend = D(n, "bn");
            if (bend > 0) t |= RealGuitarTechnique.Bend;

            var note = new RealGuitarNote
            {
                String = I(n, "s"),
                Fret = Math.Max(0, I(n, "f")),
                Techniques = t,
                SlideToFret = slide >= 0 ? slide : unpitched,
                BendSteps = (float) (bend / 2), // semitones to whole-tone steps
            };
            if (B(n, "ln")) LinkNext.Add(note);
            return note;
        }

        // feedpak marks the note that links on (Rocksmith's linkNext); the model marks the note it links into
        [ThreadStatic] private static HashSet<RealGuitarNote>? _linkNext;
        private static HashSet<RealGuitarNote> LinkNext => _linkNext ??= new HashSet<RealGuitarNote>();

        private static void MarkLinkedNotes(List<RealGuitarEvent> events)
        {
            for (int e = 0; e < events.Count; e++)
            {
                foreach (var note in events[e].Notes)
                {
                    if (!LinkNext.Contains(note)) continue;
                    for (int f = e + 1; f < events.Count; f++)
                    {
                        var next = events[f].Notes.FirstOrDefault(x => x.String == note.String);
                        if (next != null)
                        {
                            next.Techniques |= RealGuitarTechnique.Linked;
                            break;
                        }
                    }
                }
            }
            LinkNext.Clear();
        }

        private static void AddTimeline(JObject timeline, RealGuitarArrangement arrangement)
        {
            foreach (var beat in timeline["beats"] as JArray ?? new JArray())
            {
                arrangement.Beats.Add(new RealGuitarBeat
                {
                    Time = D(beat, "time"),
                    IsMeasureStart = I(beat, "measure", -1) >= 0,
                });
            }
            foreach (var section in timeline["sections"] as JArray ?? new JArray())
            {
                string name = (string?) section["name"] ?? string.Empty;
                int number = I(section, "number", 0);
                arrangement.Sections.Add(new RealGuitarSection
                {
                    Name = number > 1 ? $"{name} {number}" : name,
                    Time = D(section, "time"),
                });
            }
        }

        // ---- Small helpers ----------------------------------------------------------------------

        private static JObject ParseJson(string text)
        {
            using var reader = new JsonTextReader(new StringReader(text));
            var token = JToken.Load(reader, new JsonLoadSettings { CommentHandling = CommentHandling.Ignore });
            return token as JObject ?? throw new InvalidDataException("Expected a JSON object.");
        }

        private static int[]? ReadIntArray(JToken? token) =>
            token is JArray array ? array.Select(v => (int?) v ?? 0).ToArray() : null;

        private static double D(JToken token, string key, double fallback = 0)
        {
            var v = token[key];
            return v == null || v.Type == JTokenType.Null ? fallback : (double) v;
        }

        private static int I(JToken token, string key, int fallback = 0)
        {
            var v = token[key];
            return v == null || v.Type == JTokenType.Null ? fallback : (int) Math.Round((double) v);
        }

        private static bool B(JToken token, string key)
        {
            var v = token[key];
            return v != null && v.Type == JTokenType.Boolean && (bool) v;
        }

        // ---- The pack: a zip or a folder ----------------------------------------------------------

        private sealed class Pack : IDisposable
        {
            private readonly ZipArchive? _zip;
            private readonly string? _folder;
            private readonly string _zipRoot = string.Empty;

            public Pack(ZipArchive zip)
            {
                _zip = zip;
                // Some zips hold the pack inside one top folder
                if (zip.GetEntry("manifest.yaml") == null)
                {
                    var manifest = zip.Entries.FirstOrDefault(e =>
                        e.FullName.EndsWith("/manifest.yaml", StringComparison.OrdinalIgnoreCase) &&
                        e.FullName.Count(c => c == '/') == 1);
                    if (manifest != null) _zipRoot = manifest.FullName.Substring(0, manifest.FullName.Length - "manifest.yaml".Length);
                }
            }

            public Pack(string folder) => _folder = folder;

            private static string Clean(string relative)
            {
                string path = relative.Replace('\\', '/').TrimStart('/');
                if (path.Split('/').Any(part => part == ".."))
                    throw new InvalidDataException($"The pack points outside itself ({relative}).");
                return path;
            }

            public bool Exists(string relative)
            {
                string path = Clean(relative);
                return _zip != null ? _zip.GetEntry(_zipRoot + path) != null : File.Exists(Path.Combine(_folder!, path));
            }

            public string ReadText(string relative)
            {
                string path = Clean(relative);
                if (_zip != null)
                {
                    var entry = _zip.GetEntry(_zipRoot + path) ?? throw new FileNotFoundException($"{relative} is missing from the pack.");
                    using var stream = entry.Open();
                    using var reader = new StreamReader(stream, Encoding.UTF8, true);
                    return reader.ReadToEnd();
                }
                return File.ReadAllText(Path.Combine(_folder!, path), Encoding.UTF8);
            }

            public void Dispose() => _zip?.Dispose();
        }

        private static Pack Open(string path)
        {
            if (Directory.Exists(path))
                return new Pack(path);
            return new Pack(ZipFile.OpenRead(path));
        }
    }
}
