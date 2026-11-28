using System;
using System.IO;
using System.Text;

namespace YARG.Core.Chart.RealGuitar.GuitarPro
{
    /// <summary>
    /// Reads Guitar Pro 3, 4 and 5 files (.gp3, .gp4, .gp5). The layout follows the format as documented by
    /// the PyGuitarPro and alphaTab projects.
    /// </summary>
    internal sealed class GpBinaryReader
    {
        private readonly byte[] _data;
        private int _position;
        private int _major;
        private int _minor;

        private GpBinaryReader(byte[] data)
        {
            _data = data;
        }

        public static bool LooksLikeGuitarPro(byte[] data)
        {
            if (data.Length < 31)
                return false;
            string version = Encoding.ASCII.GetString(data, 1, Math.Min(data[0], (byte) 30));
            return version.Contains("GUITAR PRO") || version.StartsWith("CLIPBOARD");
        }

        public static GpSong Read(byte[] data) => new GpBinaryReader(data).ReadSong();

        // ------------------------------------------------------------------------------------------------
        // Primitives

        private void Need(int count)
        {
            if (_position + count > _data.Length)
                throw new InvalidDataException("The Guitar Pro file ended unexpectedly (it may be damaged).");
        }

        private byte U8() { Need(1); return _data[_position++]; }
        private sbyte I8() { Need(1); return (sbyte) _data[_position++]; }
        private bool Bool() => U8() != 0;
        private short I16() { Need(2); short v = BitConverter.ToInt16(_data, _position); _position += 2; return v; }
        private int I32() { Need(4); int v = BitConverter.ToInt32(_data, _position); _position += 4; return v; }
        private double F64() { Need(8); double v = BitConverter.ToDouble(_data, _position); _position += 8; return v; }
        private void Skip(int count) { Need(count); _position += count; }

        private static string Text(byte[] data, int offset, int count)
        {
            var chars = new char[count];
            for (int i = 0; i < count; i++)
                chars[i] = (char) data[offset + i]; // Latin-1: close enough to the files' Windows-1252
            return new string(chars).TrimEnd('\0');
        }

        /// <summary>A length byte, then <paramref name="count"/> bytes of which the first length are text.</summary>
        private string ByteSizeString(int count)
        {
            int size = U8();
            Need(count);
            string s = Text(_data, _position, Math.Min(size, count));
            _position += count;
            return s;
        }

        private string IntSizeString()
        {
            int count = I32();
            if (count < 0) count = 0;
            Need(count);
            string s = Text(_data, _position, count);
            _position += count;
            return s;
        }

        private string IntByteSizeString()
        {
            int count = I32();
            if (count <= 0)
                return string.Empty;
            return ByteSizeString(count - 1);
        }

        private bool AtLeast(int major, int minor) => _major > major || (_major == major && _minor >= minor);

        // ------------------------------------------------------------------------------------------------
        // Song

        private GpSong ReadSong()
        {
            string version = ByteSizeString(30);
            if (version.StartsWith("CLIPBOARD"))
                throw new InvalidDataException("This is a Guitar Pro clipboard file, not a song.");
            if (version.Contains("v3.00")) { _major = 3; _minor = 0; }
            else if (version.Contains("4.0")) { _major = 4; _minor = 0; }
            else if (version.Contains("v5.00")) { _major = 5; _minor = 0; }
            else if (version.Contains("v5.10") || version.Contains("v5.2")) { _major = 5; _minor = 1; }
            else throw new InvalidDataException($"Unsupported Guitar Pro version: {version}");

            var song = new GpSong();
            if (_major == 5)
                ReadInfo5(song);
            else
                ReadInfo3(song);

            if (_major < 5)
                Bool(); // triplet feel (GP5 has it per bar)
            if (_major >= 4)
                ReadLyrics();

            if (_major == 5)
            {
                if (AtLeast(5, 1))
                {
                    I32(); I32(); // master volume, reserved
                    Skip(11);     // equalizer
                }
                ReadPageSetup();
                IntByteSizeString(); // tempo name
            }

            song.Tempo = I32();
            if (_major == 5)
            {
                if (AtLeast(5, 1)) Bool(); // hide tempo
                I8();  // key
                I32(); // octave
            }
            else
            {
                I32(); // key
                if (_major == 4) I8(); // octave
            }

            var percussionChannels = ReadMidiChannels();
            if (_major == 5)
            {
                Skip(19 * 2); // directions (coda, segno, ...)
                I32();        // master reverb
            }

            int measureCount = I32();
            int trackCount = I32();
            for (int i = 0; i < measureCount; i++)
                song.MasterBars.Add(ReadMeasureHeader(song, i));

            for (int i = 0; i < trackCount; i++)
                song.Tracks.Add(ReadTrack(i, percussionChannels));
            if (_major == 5)
                Skip(AtLeast(5, 1) ? 1 : 2);

            for (int m = 0; m < measureCount; m++)
            {
                foreach (var track in song.Tracks)
                {
                    var bar = new GpBar();
                    track.Bars.Add(bar);
                    int voices = _major == 5 ? 2 : 1;
                    for (int v = 0; v < voices; v++)
                        ReadVoice(song, track, bar, m, v);
                    if (_major == 5 && _position < _data.Length)
                        U8(); // line break (missing at the very end of some files)
                }
            }

            return song;
        }

        private void ReadInfo3(GpSong song)
        {
            song.Title = IntByteSizeString();
            IntByteSizeString(); // subtitle
            song.Artist = IntByteSizeString();
            song.Album = IntByteSizeString();
            IntByteSizeString(); // words
            IntByteSizeString(); // copyright
            IntByteSizeString(); // tabbed by
            IntByteSizeString(); // instructions
            int notices = I32();
            for (int i = 0; i < notices; i++) IntByteSizeString();
        }

        private void ReadInfo5(GpSong song)
        {
            song.Title = IntByteSizeString();
            IntByteSizeString(); // subtitle
            song.Artist = IntByteSizeString();
            song.Album = IntByteSizeString();
            IntByteSizeString(); // words
            IntByteSizeString(); // music
            IntByteSizeString(); // copyright
            IntByteSizeString(); // tabbed by
            IntByteSizeString(); // instructions
            int notices = I32();
            for (int i = 0; i < notices; i++) IntByteSizeString();
        }

        private void ReadLyrics()
        {
            I32(); // track
            for (int i = 0; i < 5; i++)
            {
                I32();
                IntSizeString();
            }
        }

        private void ReadPageSetup()
        {
            Skip(4 * 2 + 4 * 4 + 4); // page size, margins, score size
            I16();                   // header and footer flags
            for (int i = 0; i < 10; i++) IntByteSizeString();
        }

        /// <summary>Reads the 64 MIDI channels; returns which are percussion (channel 10 of each port).</summary>
        private bool[] ReadMidiChannels()
        {
            var percussion = new bool[64];
            for (int i = 0; i < 64; i++)
            {
                I32();    // instrument
                Skip(6);  // volume, balance, chorus, reverb, phaser, tremolo
                Skip(2);  // unused
                percussion[i] = i % 16 == 9;
            }
            return percussion;
        }

        private GpMasterBar ReadMeasureHeader(GpSong song, int index)
        {
            var previous = index > 0 ? song.MasterBars[index - 1] : null;
            var bar = new GpMasterBar();
            if (_major == 5 && index > 0)
                Skip(1);

            int flags = U8();
            bar.Numerator = (flags & 0x01) != 0 ? I8() : previous?.Numerator ?? 4;
            bar.Denominator = (flags & 0x02) != 0 ? I8() : previous?.Denominator ?? 4;
            bar.RepeatStart = (flags & 0x04) != 0;
            if ((flags & 0x08) != 0)
            {
                int count = I8();
                // GP3/4 store the number of repeats, GP5 the number of times played
                bar.RepeatCount = _major == 5 ? Math.Max(1, count) : count + 1;
            }

            if (_major < 5 && (flags & 0x10) != 0)
            {
                int value = U8();
                // Endings are numbered cumulatively since the repeat start
                int existing = 0;
                for (int i = song.MasterBars.Count - 1; i >= 0; i--)
                {
                    if (song.MasterBars[i].RepeatStart)
                        break;
                    existing |= song.MasterBars[i].AlternateEndings;
                }
                bar.AlternateEndings = ((1 << value) - 1) ^ existing;
            }
            if ((flags & 0x20) != 0)
            {
                bar.Marker = IntByteSizeString();
                Skip(4); // colour
            }
            if ((flags & 0x40) != 0)
            {
                I8(); I8(); // key
            }
            if (_major == 5)
            {
                if ((flags & 0x10) != 0)
                    bar.AlternateEndings = U8();
                if ((flags & 0x03) != 0)
                    Skip(4); // beaming
                if ((flags & 0x10) == 0)
                    Skip(1);
                U8(); // triplet feel
            }

            return bar;
        }

        private GpTrack ReadTrack(int index, bool[] percussionChannels)
        {
            var track = new GpTrack();
            if (_major == 5 && (index == 0 || !AtLeast(5, 1)))
                Skip(1);

            int flags = U8();
            track.IsPercussion = (flags & 0x01) != 0;
            track.Name = ByteSizeString(40);
            int stringCount = I32();
            var tuning = new int[7];
            for (int i = 0; i < 7; i++) tuning[i] = I32();
            stringCount = Math.Max(1, Math.Min(7, stringCount));
            // Stored highest string first
            track.Tuning = new int[stringCount];
            for (int i = 0; i < stringCount; i++)
                track.Tuning[i] = tuning[stringCount - 1 - i];

            I32(); // port
            int channel = I32() - 1;
            I32(); // effect channel
            if (channel >= 0 && channel < percussionChannels.Length && percussionChannels[channel])
                track.IsPercussion = true;
            I32(); // fret count
            track.Capo = Math.Max(0, I32());
            Skip(4); // colour

            if (_major == 5)
            {
                I16();      // display flags
                U8();       // auto accentuation
                U8();       // bank
                U8();       // humanize
                I32(); I32(); I32(); // clef transpositions, unknown
                Skip(12);
                I32(); I32(); I32(); // RSE instrument, unknown, sound bank
                if (AtLeast(5, 1))
                {
                    I32();      // effect number
                    Skip(4);    // equalizer
                    IntByteSizeString(); // effect
                    IntByteSizeString(); // effect category
                }
                else
                {
                    I16();
                    Skip(1);
                }
            }

            return track;
        }

        // ------------------------------------------------------------------------------------------------
        // Bars, beats and notes

        private void ReadVoice(GpSong song, GpTrack track, GpBar bar, int barIndex, int voice)
        {
            int beats = I32();
            double position = 0;
            for (int i = 0; i < beats; i++)
                position += ReadBeat(song, track, bar, barIndex, voice, position);
        }

        private double ReadBeat(GpSong song, GpTrack track, GpBar bar, int barIndex, int voice, double position)
        {
            int flags = U8();
            int status = (flags & 0x40) != 0 ? U8() : 1; // 0 empty, 1 normal, 2 rest
            double duration = ReadDuration(flags);

            var beat = new GpBeat { Start = position, Duration = duration, Voice = voice };
            bool vibrato = false, naturalHarmonic = false, artificialHarmonic = false;

            if ((flags & 0x02) != 0)
                beat.ChordName = ReadChord(track.StringCount);
            if ((flags & 0x04) != 0)
                IntByteSizeString(); // text
            if ((flags & 0x08) != 0)
                ReadBeatEffects(beat, ref vibrato, ref naturalHarmonic, ref artificialHarmonic);
            if ((flags & 0x10) != 0)
            {
                double tempo = ReadMixTableChange();
                if (tempo > 0)
                    song.MasterBars[barIndex].TempoChanges.Add((position, tempo));
            }

            int stringFlags = U8();
            for (int number = 1; number <= track.StringCount; number++)
            {
                if ((stringFlags & (1 << (7 - number))) == 0)
                    continue;
                var note = ReadNote();
                note.String = track.StringCount - number; // 1 = highest string
                note.Vibrato |= vibrato;
                note.NaturalHarmonic |= naturalHarmonic;
                note.ArtificialHarmonic |= artificialHarmonic;
                beat.Notes.Add(note);
            }

            if (_major == 5)
            {
                int flags2 = I16();
                if ((flags2 & 0x0800) != 0)
                    U8();
            }

            if (status == 0)
                return 0;
            if (status == 2)
                beat.Notes.Clear();
            bar.Beats.Add(beat);
            return duration;
        }

        /// <summary>A beat's length in quarter notes.</summary>
        private double ReadDuration(int flags)
        {
            int value = I8(); // -2 whole ... 3 32nd
            double quarters = 4.0 / (1 << Math.Max(0, Math.Min(8, value + 2)));
            if ((flags & 0x01) != 0)
                quarters *= 1.5;
            if ((flags & 0x20) != 0)
            {
                int tuplet = I32();
                int times = tuplet switch
                {
                    3 => 2, 5 => 4, 6 => 4, 7 => 4, 9 => 8, 10 => 8, 11 => 8, 12 => 8, 13 => 8,
                    _ => tuplet,
                };
                if (tuplet > 0)
                    quarters *= times / (double) tuplet;
            }
            return quarters;
        }

        private string? ReadChord(int stringCount)
        {
            bool newFormat = Bool();
            if (!newFormat)
            {
                string name = IntByteSizeString();
                int firstFret = I32();
                if (firstFret != 0)
                    Skip(6 * 4);
                return name;
            }

            if (_major == 3)
            {
                Bool(); Skip(3);
                Skip(5 * 4);  // root, type, extension, bass, tonality
                Bool();       // add
                string name = ByteSizeString(22);
                Skip(3 * 4);  // fifth, ninth, eleventh
                I32();        // first fret
                Skip(6 * 4);  // frets
                Skip(7 * 4);  // barres (count, 2 frets, 2 starts, 2 ends)
                Skip(7);      // omissions
                Skip(1);
                return name;
            }
            else
            {
                Bool(); Skip(3);
                Skip(3);      // root, type, extension
                Skip(2 * 4);  // bass, tonality
                Bool();       // add
                string name = ByteSizeString(22);
                Skip(3);      // fifth, ninth, eleventh
                I32();        // first fret
                Skip(7 * 4);  // frets
                Skip(1 + 15); // barres
                Skip(7);      // omissions
                Skip(1);
                Skip(7);      // fingering
                Bool();       // show
                return name;
            }
        }

        private void ReadBeatEffects(GpBeat beat, ref bool vibrato, ref bool naturalHarmonic, ref bool artificialHarmonic)
        {
            if (_major == 3)
            {
                int flags1 = U8();
                vibrato |= (flags1 & 0x03) != 0;
                if ((flags1 & 0x20) != 0)
                {
                    int slap = U8();
                    ApplySlap(beat, slap);
                    I32(); // tremolo bar depth, or unused
                }
                if ((flags1 & 0x40) != 0)
                    Skip(2); // stroke
                naturalHarmonic |= (flags1 & 0x04) != 0;
                artificialHarmonic |= (flags1 & 0x08) != 0;
                return;
            }

            int f1 = I8(), f2 = I8();
            vibrato |= (f1 & 0x02) != 0;
            if ((f1 & 0x20) != 0)
                ApplySlap(beat, I8());
            if ((f2 & 0x04) != 0)
                ReadBend(); // tremolo bar
            if ((f1 & 0x40) != 0)
                Skip(2); // stroke
            if ((f2 & 0x02) != 0)
                I8(); // pick stroke
        }

        private static void ApplySlap(GpBeat beat, int slap)
        {
            switch (slap)
            {
                case 1: beat.Tap = true; break;
                case 2: beat.Slap = true; break;
                case 3: beat.Pop = true; break;
            }
        }

        /// <summary>Reads a mix table change; returns the new tempo, or -1.</summary>
        private double ReadMixTableChange()
        {
            sbyte instrument = I8();
            if (_major == 5)
            {
                I32(); I32(); I32(); // RSE instrument
                if (AtLeast(5, 1)) I32(); else { I16(); Skip(1); }
                if (!AtLeast(5, 1)) Skip(1);
            }
            var values = new sbyte[6];
            for (int i = 0; i < 6; i++) values[i] = I8();
            if (_major == 5)
                IntByteSizeString(); // tempo name
            int tempo = I32();

            foreach (var value in values)
            {
                if (value >= 0) I8(); // transition length
            }
            if (tempo >= 0)
            {
                I8();
                if (_major == 5 && AtLeast(5, 1)) Bool(); // hide tempo
            }
            if (_major >= 4)
                I8(); // apply to all tracks flags
            if (_major == 5)
            {
                I8(); // wah
                if (AtLeast(5, 1))
                {
                    IntByteSizeString();
                    IntByteSizeString();
                }
            }
            _ = instrument;
            return tempo > 0 ? tempo : -1;
        }

        private GpNote ReadNote()
        {
            var note = new GpNote();
            int flags = U8();
            note.Ghost = (flags & 0x04) != 0;
            note.Accent = (flags & 0x40) != 0 || (_major == 5 && (flags & 0x02) != 0);

            int type = 1;
            if ((flags & 0x20) != 0)
                type = U8();
            if (_major < 5 && (flags & 0x01) != 0)
            {
                I8(); I8(); // independent duration
            }
            if ((flags & 0x10) != 0)
                I8(); // dynamics
            if ((flags & 0x20) != 0)
                note.Fret = Math.Max(0, (int) I8());
            if ((flags & 0x80) != 0)
            {
                I8(); I8(); // fingering
            }
            if (_major == 5)
            {
                if ((flags & 0x01) != 0)
                    F64(); // duration percent
                U8(); // flags 2
            }

            note.TieDestination = type == 2;
            note.Dead = type == 3;

            if ((flags & 0x08) != 0)
                ReadNoteEffects(note);
            return note;
        }

        private void ReadNoteEffects(GpNote note)
        {
            if (_major == 3)
            {
                int flags = U8();
                note.HopoOrigin = (flags & 0x02) != 0;
                note.LetRing = (flags & 0x08) != 0;
                if ((flags & 0x01) != 0)
                    note.BendSemitones = ReadBend();
                if ((flags & 0x10) != 0)
                    Skip(4); // grace note
                if ((flags & 0x04) != 0)
                    note.Slide = GpSlide.Shift;
                return;
            }

            int f1 = I8(), f2 = I8();
            note.HopoOrigin = (f1 & 0x02) != 0;
            note.LetRing = (f1 & 0x08) != 0;
            note.PalmMute = (f2 & 0x02) != 0;
            note.Vibrato |= (f2 & 0x40) != 0;
            if ((f1 & 0x01) != 0)
                note.BendSemitones = ReadBend();
            if ((f1 & 0x10) != 0)
                Skip(_major == 5 ? 5 : 4); // grace note
            if ((f2 & 0x04) != 0)
                I8(); // tremolo picking
            if ((f2 & 0x08) != 0)
            {
                if (_major == 5)
                {
                    note.Slide = (GpSlide) (U8() & 0x3F);
                }
                else
                {
                    note.Slide = I8() switch
                    {
                        -2 => GpSlide.IntoFromAbove,
                        -1 => GpSlide.IntoFromBelow,
                        1 => GpSlide.Shift,
                        2 => GpSlide.Legato,
                        3 => GpSlide.OutDown,
                        4 => GpSlide.OutUp,
                        _ => GpSlide.None,
                    };
                }
            }
            if ((f2 & 0x10) != 0)
            {
                int harmonic = I8();
                switch (harmonic)
                {
                    case 1: note.NaturalHarmonic = true; break;
                    case 4: note.PinchHarmonic = true; break;
                    default: note.ArtificialHarmonic = true; break;
                }
                if (_major == 5)
                {
                    if (harmonic == 2) Skip(3);
                    else if (harmonic == 3) Skip(1);
                }
            }
            if ((f2 & 0x20) != 0)
                Skip(2); // trill
        }

        /// <summary>Reads a bend; returns its highest point in semitones.</summary>
        private double ReadBend()
        {
            I8();  // type
            I32(); // value
            int points = I32();
            int highest = 0;
            for (int i = 0; i < points; i++)
            {
                I32(); // position
                highest = Math.Max(highest, I32());
                Bool(); // vibrato
            }
            return highest / 50.0; // stored in hundredths of a tone
        }
    }
}
