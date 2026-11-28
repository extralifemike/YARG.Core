using System;
using System.Collections.Generic;

namespace YARG.Core.Chart.RealGuitar
{
    // Source-neutral model of a real guitar/bass arrangement. Rocksmith CDLC is converted into this
    // first; other sources (e.g. feedBack's feedpak) can produce the same model later. Times are in
    // seconds relative to the source chart's own audio.

    public enum RealGuitarArrangementType
    {
        Lead,
        Rhythm,
        Combo,
        Bass,
    }

    [Flags]
    public enum RealGuitarTechnique : uint
    {
        None           = 0,
        HammerOn       = 1u << 0,
        PullOff        = 1u << 1,
        Tap            = 1u << 2,
        Slide          = 1u << 3,
        UnpitchedSlide = 1u << 4,
        Bend           = 1u << 5,
        Vibrato        = 1u << 6,
        PalmMute       = 1u << 7,
        FretHandMute   = 1u << 8,
        Harmonic       = 1u << 9,
        PinchHarmonic  = 1u << 10,
        Tremolo        = 1u << 11,
        Accent         = 1u << 12,
        Slap           = 1u << 13,
        Pop            = 1u << 14,
        /// <summary>Shown in the chart but not scored by the source game.</summary>
        Ignore         = 1u << 15,
        /// <summary>
        /// Continues the previous note on the same string without a new pick (Rocksmith's linkNext): the
        /// note a slide lands on, or a held note carried on. Merged into that note, not played again.
        /// </summary>
        Linked         = 1u << 16,
    }

    /// <summary>A single fretted (or open) string.</summary>
    public sealed class RealGuitarNote
    {
        /// <summary>0 = lowest string.</summary>
        public int String;
        /// <summary>Absolute fret on the neck, 0 = open.</summary>
        public int Fret;
        public RealGuitarTechnique Techniques;
        /// <summary>Destination fret of a slide, or -1.</summary>
        public int SlideToFret = -1;
        /// <summary>Largest bend in the note, in whole-tone steps (0.5 = half step).</summary>
        public float BendSteps;
    }

    /// <summary>One or more strings struck at the same moment (a single note or a chord).</summary>
    public sealed class RealGuitarEvent
    {
        public double Time;
        public double Sustain;
        public string ChordName = string.Empty;
        public bool IsArpeggio;

        /// <summary>
        /// Where the fretting hand sits for this event: the lowest fret under the index finger, and how many
        /// frets the hand covers (usually 4). 0 if the chart doesn't say.
        /// </summary>
        public int AnchorFret;
        public int AnchorWidth;

        /// <summary>For chords: when the chord shape is released (Rocksmith's hand shape). 0 if not held.</summary>
        public double HandShapeEnd;
        public readonly List<RealGuitarNote> Notes = new();

        public bool IsChord => Notes.Count > 1;
    }

    public sealed class RealGuitarSection
    {
        public string Name = string.Empty;
        public double Time;
    }

    public sealed class RealGuitarBeat
    {
        public double Time;
        public bool IsMeasureStart;
    }

    /// <summary>
    /// A phrase iteration with its notes at every difficulty level that phrase has.
    /// Level 0 is the sparsest; the last level is the full transcription.
    /// </summary>
    public sealed class RealGuitarPhrase
    {
        public string Name = string.Empty;
        public double StartTime;
        public double EndTime;
        public bool IsSolo;
        public readonly List<List<RealGuitarEvent>> Levels = new();

        public int MaxLevel => Levels.Count - 1;
    }

    public sealed class RealGuitarArrangement
    {
        public string Name = string.Empty;
        public RealGuitarArrangementType Type;

        public string SongName = string.Empty;
        public string ArtistName = string.Empty;
        public double SongLength;

        public int StringCount = 6;

        /// <summary>Semitone offset of each string from standard tuning (E A D G B E / E A D G).</summary>
        public int[] TuningOffsets = new int[6];
        /// <summary>Overall pitch offset in cents (e.g. -50 for A=427ish quarter-flat recordings).</summary>
        public double CentOffset;
        /// <summary>Capo fret, or 0 for none.</summary>
        public int Capo;

        public readonly List<RealGuitarBeat> Beats = new();
        public readonly List<RealGuitarSection> Sections = new();
        public readonly List<RealGuitarPhrase> Phrases = new();

        private static readonly int[] StandardGuitar = { 40, 45, 50, 55, 59, 64 }; // E2 A2 D3 G3 B3 E4
        private static readonly int[] StandardBass   = { 28, 33, 38, 43, 47, 52 }; // E1 A1 D2 G2 (B2 E3 unused)

        public bool IsBass => Type == RealGuitarArrangementType.Bass;

        /// <summary>MIDI note of each open string, including tuning offsets (not capo).</summary>
        public int GetOpenStringMidi(int stringIndex)
        {
            var standard = IsBass ? StandardBass : StandardGuitar;
            return standard[stringIndex] + TuningOffsets[stringIndex];
        }

        /// <summary>Sounding MIDI note of a fretted string. Pitch detection should also apply <see cref="CentOffset"/>.</summary>
        public int GetMidiNote(int stringIndex, int fret)
        {
            int effectiveFret = fret == 0 ? Capo : fret;
            return GetOpenStringMidi(stringIndex) + effectiveFret;
        }

        /// <summary>
        /// Flattens the arrangement to a single note list, choosing for every phrase the level at the given
        /// fraction (0..1) of that phrase's own maximum. 1 gives the full transcription.
        /// </summary>
        public List<RealGuitarEvent> GetEvents(double difficultyFraction)
        {
            var events = new List<RealGuitarEvent>();
            foreach (var phrase in Phrases)
            {
                if (phrase.Levels.Count == 0)
                    continue;

                int level = (int) Math.Round(phrase.MaxLevel * Math.Max(0, Math.Min(1, difficultyFraction)));
                events.AddRange(phrase.Levels[level]);
            }

            events.Sort((a, b) => a.Time.CompareTo(b.Time));
            return events;
        }
    }
}
