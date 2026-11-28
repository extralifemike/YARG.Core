using System;
using System.Collections.Generic;

namespace YARG.Core.Chart.RealGuitar.GuitarPro
{
    /// <summary>
    /// A Guitar Pro file, reduced to what a real guitar chart needs. Positions and lengths are in quarter notes.
    /// </summary>
    public sealed class GpSong
    {
        public string Title = string.Empty;
        public string Artist = string.Empty;
        public string Album = string.Empty;
        /// <summary>Starting tempo (quarter notes per minute).</summary>
        public double Tempo = 120;
        public readonly List<GpMasterBar> MasterBars = new();
        public readonly List<GpTrack> Tracks = new();
    }

    public sealed class GpMasterBar
    {
        public int Numerator = 4;
        public int Denominator = 4;
        public bool RepeatStart;
        /// <summary>For a repeat's closing bar: how many times the section plays in total. 0 if not a repeat end.</summary>
        public int RepeatCount;
        /// <summary>Alternate endings this bar belongs to (bit 0 = 1st ending). 0 = every pass.</summary>
        public int AlternateEndings;
        /// <summary>Section name (a marker), or null.</summary>
        public string? Marker;
        /// <summary>Tempo changes inside the bar: (position in the bar in quarter notes, quarter notes per minute).</summary>
        public readonly List<(double Position, double Tempo)> TempoChanges = new();

        /// <summary>The bar's length in quarter notes.</summary>
        public double Length => Numerator * 4.0 / Math.Max(1, Denominator);
    }

    public sealed class GpTrack
    {
        public string Name = string.Empty;
        /// <summary>MIDI note of each open string, lowest string first.</summary>
        public int[] Tuning = Array.Empty<int>();
        public int Capo;
        public bool IsPercussion;
        /// <summary>One bar per master bar.</summary>
        public readonly List<GpBar> Bars = new();

        public int StringCount => Tuning.Length;
    }

    public sealed class GpBar
    {
        /// <summary>Beats of every voice, by start position in the bar.</summary>
        public readonly List<GpBeat> Beats = new();
    }

    [Flags]
    public enum GpSlide
    {
        None = 0,
        /// <summary>Slide to the next note, which is picked again.</summary>
        Shift = 1,
        /// <summary>Slide to the next note without picking it.</summary>
        Legato = 2,
        OutDown = 4,
        OutUp = 8,
        IntoFromBelow = 16,
        IntoFromAbove = 32,
    }

    public sealed class GpBeat
    {
        /// <summary>Start in the bar (quarter notes).</summary>
        public double Start;
        /// <summary>Length (quarter notes).</summary>
        public double Duration;
        public int Voice;
        public string? ChordName;
        public bool Tap;
        public bool Slap;
        public bool Pop;
        public readonly List<GpNote> Notes = new();
    }

    public sealed class GpNote
    {
        /// <summary>0 = lowest string.</summary>
        public int String;
        /// <summary>Fret as written (relative to the capo, as Guitar Pro shows it).</summary>
        public int Fret;
        /// <summary>Continues the previous note on this string (no new pick).</summary>
        public bool TieDestination;
        public bool Dead;
        public bool Ghost;
        /// <summary>Hammer-on or pull-off from this note to the next on the string.</summary>
        public bool HopoOrigin;
        public bool LetRing;
        public bool PalmMute;
        public bool Vibrato;
        public bool Accent;
        public bool Tapped;
        public bool NaturalHarmonic;
        public bool ArtificialHarmonic;
        public bool PinchHarmonic;
        public GpSlide Slide;
        /// <summary>Highest bend, in semitones.</summary>
        public double BendSemitones;
    }
}
