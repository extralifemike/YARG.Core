using System;
using System.Collections.Generic;
using System.Linq;

namespace YARG.Core.Chart.RealGuitar.GuitarPro
{
    /// <summary>A note of a Guitar Pro track placed on the played-out timeline (repeats unrolled).</summary>
    public sealed class GpTimedNote
    {
        /// <summary>Start, in quarter notes from the start of the tab.</summary>
        public double Quarter;
        /// <summary>Length in quarter notes (ties merged in).</summary>
        public double Length;
        public GpNote Note = null!;
        public GpBeat Beat = null!;
    }

    /// <summary>
    /// Turns a Guitar Pro track into a <see cref="RealGuitarArrangement"/>, given where each quarter note of the
    /// tab falls in the song (see <see cref="GuitarProAligner"/>).
    /// </summary>
    public static class GuitarProConverter
    {
        private static readonly int[] StandardGuitar = { 40, 45, 50, 55, 59, 64 };
        private static readonly int[] StandardBass = { 28, 33, 38, 43 };

        /// <summary>Whether a track looks like a bass: four or five low strings, or named so.</summary>
        public static bool LooksLikeBass(GpTrack track) =>
            track.Name.IndexOf("bass", StringComparison.OrdinalIgnoreCase) >= 0 ||
            track.Name.IndexOf("basse", StringComparison.OrdinalIgnoreCase) >= 0 ||
            (track.Tuning.Length > 0 && track.Tuning[0] < 36 && track.Tuning.Length <= 6);

        /// <summary>The order the bars are played in (repeats and alternate endings played out), with each played
        /// bar's start in quarter notes.</summary>
        public static List<(int MasterBar, double Start)> PlayedBars(GpSong song)
        {
            var played = new List<(int, double)>();
            int index = 0, repeatStart = 0, pass = 0, guard = 0;
            bool jumped = false;
            double position = 0;

            while (index < song.MasterBars.Count && guard++ < 100000)
            {
                var bar = song.MasterBars[index];
                if (bar.RepeatStart && !jumped)
                {
                    repeatStart = index;
                    pass = 0;
                }
                jumped = false;

                // An alternate ending is only played on its pass
                if (bar.AlternateEndings != 0 && (bar.AlternateEndings & (1 << Math.Min(30, pass))) == 0)
                {
                    index++;
                    continue;
                }

                played.Add((index, position));
                position += bar.Length;

                if (bar.RepeatCount > 0 && pass < bar.RepeatCount - 1)
                {
                    pass++;
                    index = repeatStart;
                    jumped = true;
                    continue;
                }
                index++;
            }
            return played;
        }

        /// <summary>The track's notes on the played-out timeline, ties merged into the notes they continue.</summary>
        public static List<GpTimedNote> TimedNotes(GpSong song, int trackIndex)
        {
            var track = song.Tracks[trackIndex];
            var notes = new List<GpTimedNote>();
            var lastOnString = new Dictionary<int, GpTimedNote>();

            foreach (var (masterBar, start) in PlayedBars(song))
            {
                if (masterBar >= track.Bars.Count)
                    continue;
                var beats = track.Bars[masterBar].Beats.OrderBy(b => b.Start).ThenBy(b => b.Voice);
                foreach (var beat in beats)
                {
                    foreach (var note in beat.Notes)
                    {
                        double quarter = start + beat.Start;
                        if (note.TieDestination && lastOnString.TryGetValue(note.String, out var tied))
                        {
                            tied.Length = Math.Max(tied.Length, quarter + beat.Duration - tied.Quarter);
                            tied.Note.Vibrato |= note.Vibrato;
                            continue;
                        }

                        var timed = new GpTimedNote { Quarter = quarter, Length = beat.Duration, Note = note, Beat = beat };
                        notes.Add(timed);
                        lastOnString[note.String] = timed;
                    }
                }
            }

            notes.Sort((a, b) => a.Quarter.CompareTo(b.Quarter));
            return notes;
        }

        /// <summary>Distinct note start positions (quarter notes) of a track, for lining it up with a song.</summary>
        public static List<double> Onsets(GpSong song, int trackIndex)
        {
            var onsets = new List<double>();
            foreach (var note in TimedNotes(song, trackIndex))
            {
                if (onsets.Count == 0 || note.Quarter - onsets[^1] > 1e-6)
                    onsets.Add(note.Quarter);
            }
            return onsets;
        }

        /// <summary>
        /// Builds an arrangement from a track. <paramref name="toSeconds"/> gives the song time of a position in
        /// quarter notes (or NaN if it falls outside the song).
        /// </summary>
        public static RealGuitarArrangement Convert(GpSong song, int trackIndex, RealGuitarArrangementType type,
            string name, Func<double, double> toSeconds, List<string>? warnings = null)
        {
            var track = song.Tracks[trackIndex];
            bool bass = type == RealGuitarArrangementType.Bass;
            var standard = bass ? StandardBass : StandardGuitar;

            // Extended-range instruments: keep the highest strings that fit
            int stringCount = Math.Min(track.StringCount, standard.Length);
            int dropped = track.StringCount - stringCount; // lowest strings that can't be shown
            if (dropped > 0)
                warnings?.Add($"{track.Name}: has {track.StringCount} strings; notes on the lowest {dropped} are left out.");

            var arrangement = new RealGuitarArrangement
            {
                Name = name,
                Type = type,
                SongName = song.Title,
                ArtistName = song.Artist,
                StringCount = bass ? 4 : 6,
                Capo = track.Capo,
            };
            for (int i = 0; i < stringCount; i++)
                arrangement.TuningOffsets[i] = track.Tuning[i + dropped] - standard[i];

            var timed = TimedNotes(song, trackIndex);

            // Per string, the next note: for hammer-ons, pull-offs and slides
            var next = new Dictionary<GpTimedNote, GpTimedNote>();
            foreach (var group in timed.GroupBy(n => n.Note.String))
            {
                GpTimedNote? previous = null;
                foreach (var note in group.OrderBy(n => n.Quarter))
                {
                    if (previous != null)
                        next[previous] = note;
                    previous = note;
                }
            }

            int Absolute(int fret) => fret > 0 ? fret + track.Capo : 0;

            var techniques = new Dictionary<GpTimedNote, RealGuitarTechnique>();
            var slideTo = new Dictionary<GpTimedNote, int>();
            foreach (var note in timed)
            {
                var t = techniques.TryGetValue(note, out var existing) ? existing : RealGuitarTechnique.None;
                var n = note.Note;
                if (n.Dead) t |= RealGuitarTechnique.FretHandMute;
                if (n.PalmMute) t |= RealGuitarTechnique.PalmMute;
                if (n.Vibrato) t |= RealGuitarTechnique.Vibrato;
                if (n.Accent) t |= RealGuitarTechnique.Accent;
                if (n.NaturalHarmonic || n.ArtificialHarmonic) t |= RealGuitarTechnique.Harmonic;
                if (n.PinchHarmonic) t |= RealGuitarTechnique.PinchHarmonic;
                if (n.BendSemitones > 0.1) t |= RealGuitarTechnique.Bend;
                if (n.Tapped || note.Beat.Tap) t |= RealGuitarTechnique.Tap;
                if (note.Beat.Slap) t |= RealGuitarTechnique.Slap;
                if (note.Beat.Pop) t |= RealGuitarTechnique.Pop;

                next.TryGetValue(note, out var following);
                bool followsClosely = following != null && following.Quarter - (note.Quarter + note.Length) < 0.01;

                if (n.HopoOrigin && following != null && followsClosely && following.Note.Fret != n.Fret)
                {
                    var f = techniques.TryGetValue(following, out var e) ? e : RealGuitarTechnique.None;
                    f |= following.Note.Fret > n.Fret ? RealGuitarTechnique.HammerOn : RealGuitarTechnique.PullOff;
                    techniques[following] = f;
                }

                if ((n.Slide & (GpSlide.Shift | GpSlide.Legato)) != 0 && following != null && followsClosely &&
                    following.Note.Fret != n.Fret)
                {
                    t |= RealGuitarTechnique.Slide;
                    slideTo[note] = Absolute(following.Note.Fret);
                    if ((n.Slide & GpSlide.Legato) != 0)
                    {
                        var f = techniques.TryGetValue(following, out var e) ? e : RealGuitarTechnique.None;
                        techniques[following] = f | RealGuitarTechnique.Linked;
                    }
                }
                else if ((n.Slide & GpSlide.OutDown) != 0 && n.Fret > 1)
                {
                    t |= RealGuitarTechnique.UnpitchedSlide;
                    slideTo[note] = Math.Max(1, Absolute(n.Fret) - 5);
                }
                else if ((n.Slide & GpSlide.OutUp) != 0)
                {
                    t |= RealGuitarTechnique.UnpitchedSlide;
                    slideTo[note] = Math.Min(24, Absolute(n.Fret) + 5);
                }

                techniques[note] = t;
            }

            // Group notes struck together into events
            var events = new List<RealGuitarEvent>();
            RealGuitarEvent? current = null;
            double currentQuarter = double.NaN;
            foreach (var note in timed)
            {
                int stringIndex = note.Note.String - dropped;
                if (stringIndex < 0 || stringIndex >= arrangement.StringCount)
                    continue;
                double time = toSeconds(note.Quarter);
                if (double.IsNaN(time) || time < 0)
                    continue;

                if (current == null || Math.Abs(note.Quarter - currentQuarter) > 1e-6)
                {
                    current = new RealGuitarEvent { Time = time };
                    currentQuarter = note.Quarter;
                    if (!string.IsNullOrEmpty(note.Beat.ChordName))
                        current.ChordName = note.Beat.ChordName!;
                    events.Add(current);
                }

                double end = toSeconds(note.Quarter + note.Length);
                double length = double.IsNaN(end) ? 0 : end - time;
                // Short notes aren't held; longer ones sustain for most of their length (Rocksmith style)
                double sustain = length >= 0.35 ? length * 0.92 : 0;
                current.Sustain = Math.Max(current.Sustain, sustain);

                current.Notes.Add(new RealGuitarNote
                {
                    String = stringIndex,
                    Fret = Absolute(note.Note.Fret),
                    Techniques = techniques[note],
                    SlideToFret = slideTo.TryGetValue(note, out int target) ? target : -1,
                    BendSteps = (float) (note.Note.BendSemitones / 2),
                });
            }

            foreach (var ev in events)
            {
                ev.Notes.Sort((a, b) => a.String.CompareTo(b.String));
                if (ev.IsChord && ev.Sustain > 0)
                    ev.HandShapeEnd = ev.Time + ev.Sustain;
            }

            SetAnchors(events);

            // One phrase per section (markers), each with a single level: the full transcription
            var phraseStarts = new List<(double Time, string Name)>();
            foreach (var (masterBar, start) in PlayedBars(song))
            {
                string? marker = song.MasterBars[masterBar].Marker;
                if (string.IsNullOrEmpty(marker))
                    continue;
                double time = toSeconds(start);
                if (!double.IsNaN(time) && time >= 0)
                {
                    phraseStarts.Add((time, marker!));
                    arrangement.Sections.Add(new RealGuitarSection { Name = marker!, Time = time });
                }
            }
            if (phraseStarts.Count == 0 || (events.Count > 0 && phraseStarts[0].Time > events[0].Time))
                phraseStarts.Insert(0, (0, "Intro"));

            for (int i = 0; i < phraseStarts.Count; i++)
            {
                double from = phraseStarts[i].Time;
                double to = i + 1 < phraseStarts.Count ? phraseStarts[i + 1].Time : double.MaxValue;
                var phrase = new RealGuitarPhrase
                {
                    Name = phraseStarts[i].Name,
                    StartTime = from,
                    EndTime = to == double.MaxValue ? (events.Count > 0 ? events[^1].Time + events[^1].Sustain + 1 : from) : to,
                };
                phrase.Levels.Add(events.Where(e => e.Time >= from - 1e-6 && e.Time < to - 1e-6).ToList());
                arrangement.Phrases.Add(phrase);
            }

            if (events.Count > 0)
                arrangement.SongLength = events[^1].Time + events[^1].Sustain + 2;

            // Beat grid, for the highway's beat lines when previewed on its own
            foreach (var (masterBar, start) in PlayedBars(song))
            {
                var bar = song.MasterBars[masterBar];
                int beats = Math.Max(1, (int) Math.Round(bar.Length));
                for (int b = 0; b < beats; b++)
                {
                    double time = toSeconds(start + b * bar.Length / beats);
                    if (!double.IsNaN(time) && time >= 0)
                        arrangement.Beats.Add(new RealGuitarBeat { Time = time, IsMeasureStart = b == 0 });
                }
            }

            return arrangement;
        }

        /// <summary>
        /// Where the fretting hand sits (Rocksmith's anchors), which tabs don't say: the lowest fretted note,
        /// kept while the following notes still fit in a four-fret hand.
        /// </summary>
        private static void SetAnchors(List<RealGuitarEvent> events)
        {
            int anchor = 1;
            foreach (var ev in events)
            {
                int low = int.MaxValue, high = 0;
                foreach (var note in ev.Notes)
                {
                    if (note.Fret <= 0) continue;
                    low = Math.Min(low, note.Fret);
                    high = Math.Max(high, note.Fret);
                }
                if (low != int.MaxValue && (low < anchor || high > anchor + 3))
                    anchor = Math.Max(1, high - low > 3 ? low : Math.Min(low, Math.Max(1, high - 3)));
                ev.AnchorFret = anchor;
                ev.AnchorWidth = 4;
            }
        }
    }
}
