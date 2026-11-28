using System;

namespace YARG.Core.Chart
{
    public class ProGuitarNote : Note<ProGuitarNote>
    {
        private ProGuitarNoteFlags _proFlags;
        public ProGuitarNoteFlags ProFlags;

        public int String   { get; }
        public int Fret     { get; }

        public ProGuitarNoteType Type { get; set; }

        public bool IsStrum => Type == ProGuitarNoteType.Strum;
        public bool IsHopo  => Type == ProGuitarNoteType.Hopo;
        public bool IsTap   => Type == ProGuitarNoteType.Tap;

        public bool IsSustain => TickLength > 0;

        public bool IsExtendedSustain => (ProFlags & ProGuitarNoteFlags.ExtendedSustain) != 0;
        public bool IsDisjoint        => (ProFlags & ProGuitarNoteFlags.Disjoint) != 0;

        public bool IsMuted => (ProFlags & ProGuitarNoteFlags.Muted) != 0;

        public bool IsPalmMuted     => (ProFlags & ProGuitarNoteFlags.PalmMute) != 0;
        public bool IsHarmonic      => (ProFlags & ProGuitarNoteFlags.Harmonic) != 0;
        public bool IsPinchHarmonic => (ProFlags & ProGuitarNoteFlags.PinchHarmonic) != 0;
        public bool IsBend          => (ProFlags & ProGuitarNoteFlags.Bend) != 0;
        public bool IsSlide         => (ProFlags & ProGuitarNoteFlags.Slide) != 0;
        public bool IsVibrato       => (ProFlags & ProGuitarNoteFlags.Vibrato) != 0;
        public bool IsPullOff       => (ProFlags & ProGuitarNoteFlags.PullOff) != 0;

        /// <summary>Destination fret of a slide, or -1 if the note does not slide.</summary>
        public int SlideToFret { get; set; } = -1;

        /// <summary>
        /// When the slide starts and lands (absolute seconds). 0 for both means it slides over the whole note.
        /// A note that is held, then slides, then held at the new fret has the slide in the middle.
        /// </summary>
        public double SlideStartTime { get; set; }
        public double SlideEndTime { get; set; }

        /// <summary>Largest bend in the note, in whole-tone steps (0.5 = half step).</summary>
        public float BendSteps { get; set; }

        /// <summary>The name of the chord this note belongs to, if the source chart provides one.</summary>
        public string ChordName { get; set; } = string.Empty;

        /// <summary>
        /// Where the fretting hand sits for this note (Rocksmith's anchor): the fret under the index finger and
        /// how many frets the hand covers. 0 when the chart doesn't say.
        /// </summary>
        public int AnchorFret { get; set; }
        public int AnchorWidth { get; set; }

        /// <summary>
        /// For chords: the time the chord shape is released (Rocksmith's hand shape), drawn as a held shape.
        /// Display only; it is not scored like a sustain. 0 if the chord isn't held.
        /// </summary>
        public double HandShapeEnd { get; set; }

        public ProGuitarNote(ProGuitarString proString, int proFret, ProGuitarNoteType type, ProGuitarNoteFlags proFlags,
            NoteFlags flags, double time, double timeLength, uint tick, uint tickLength)
            : this((int) proString, proFret, type, proFlags, flags, time, timeLength, tick, tickLength)
        {
        }

        public ProGuitarNote(int proString, int proFret, ProGuitarNoteType type, ProGuitarNoteFlags proFlags,
            NoteFlags flags, double time, double timeLength, uint tick, uint tickLength)
            : base(flags, time, timeLength, tick, tickLength)
        {
            String = proString;
            Fret = proFret;
            Type = type;

            ProFlags = _proFlags = proFlags;
        }

        public ProGuitarNote(ProGuitarNote other) : base(other)
        {
            String = other.String;
            Fret = other.Fret;
            Type = other.Type;

            ProFlags = _proFlags = other._proFlags;

            SlideToFret = other.SlideToFret;
            SlideStartTime = other.SlideStartTime;
            SlideEndTime = other.SlideEndTime;
            BendSteps = other.BendSteps;
            ChordName = other.ChordName;
            AnchorFret = other.AnchorFret;
            AnchorWidth = other.AnchorWidth;
            HandShapeEnd = other.HandShapeEnd;
        }

        /// <summary>Adds technique flags that are part of the chart (kept when the note is reset).</summary>
        public void AddProFlags(ProGuitarNoteFlags flags)
        {
            _proFlags |= flags;
            ProFlags |= flags;
        }

        public override void AddChildNote(ProGuitarNote note)
        {
            // TODO Check if string+fret already exists in the parent and skip adding if it does

            base.AddChildNote(note);
        }

        public override void ResetNoteState()
        {
            base.ResetNoteState();
            ProFlags = _proFlags;
        }

        protected override void CopyFlags(ProGuitarNote other)
        {
            _proFlags = other._proFlags;
            ProFlags = other.ProFlags;

            Type = other.Type;
        }

        protected override ProGuitarNote CloneNote()
        {
            return new(this);
        }
    }

    public enum ProGuitarString
    {
        Red,
        Green,
        Orange,
        Blue,
        Yellow,
        Purple,
    }

    public enum ProGuitarNoteType
    {
        Strum,
        Hopo,
        Tap,
    }

    [Flags]
    public enum ProGuitarNoteFlags
    {
        None = 0,

        ExtendedSustain = 1 << 0,
        Disjoint        = 1 << 1,

        Muted = 1 << 2, // TODO: would this make more sense as its own note type? physically, only strums can be muted

        // Real guitar techniques (from Rocksmith-style charts)
        PalmMute       = 1 << 3,
        Harmonic       = 1 << 4,
        PinchHarmonic  = 1 << 5,
        Bend           = 1 << 6,
        Slide          = 1 << 7,
        UnpitchedSlide = 1 << 8,
        Vibrato        = 1 << 9,
        Accent         = 1 << 10,
        Tremolo        = 1 << 11,
        Slap           = 1 << 12,
        Pop            = 1 << 13,

        /// <summary>Displayed but not scored.</summary>
        Unscored       = 1 << 14,

        /// <summary>A HOPO played by pulling off (rather than hammering on).</summary>
        PullOff        = 1 << 15,
    }
}
