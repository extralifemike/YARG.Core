using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace YARG.Core.Chart.RealGuitar.Rocksmith
{
    // Rocksmith 2014 SNG (PC) reader. The SNG is the compiled arrangement the game reads at runtime:
    // AES-256-CTR encrypted, then zlib compressed, then a little-endian binary layout.
    // Layout reference: Rocksmith2014.NET (MIT) by Tapio Malmberg.

    [Flags]
    public enum SngNoteMask : uint
    {
        None           = 0,
        Chord          = 1u << 1,
        Open           = 1u << 2,
        FretHandMute   = 1u << 3,  // chords
        Tremolo        = 1u << 4,
        Harmonic       = 1u << 5,
        PalmMute       = 1u << 6,
        Slap           = 1u << 7,
        Pluck          = 1u << 8,
        HammerOn       = 1u << 9,
        PullOff        = 1u << 10,
        Slide          = 1u << 11,
        Bend           = 1u << 12,
        Sustain        = 1u << 13,
        Tap            = 1u << 14,
        PinchHarmonic  = 1u << 15,
        Vibrato        = 1u << 16,
        Mute           = 1u << 17, // single notes
        Ignore         = 1u << 18,
        LeftHand       = 1u << 19,
        RightHand      = 1u << 20,
        HighDensity    = 1u << 21,
        UnpitchedSlide = 1u << 22,
        Single         = 1u << 23,
        ChordNotes     = 1u << 24,
        DoubleStop     = 1u << 25,
        Accent         = 1u << 26,
        Parent         = 1u << 27,
        Child          = 1u << 28,
        Arpeggio       = 1u << 29,
        ChordPanel     = 1u << 31,
    }

    public sealed class SngBeat
    {
        public float Time;
        public short Measure;
        public short Beat;
        public bool IsFirstOfMeasure;
    }

    public sealed class SngPhrase
    {
        public bool Solo;
        public bool Ignore;
        public int MaxDifficulty;
        public string Name = string.Empty;
    }

    public sealed class SngChord
    {
        public sbyte[] Frets = new sbyte[6];
        public sbyte[] Fingers = new sbyte[6];
        public string Name = string.Empty;
        public bool IsArpeggio;
    }

    public sealed class SngChordNotes
    {
        public SngNoteMask[] Mask = new SngNoteMask[6];
        public float[] MaxBend = new float[6];
        public sbyte[] SlideTo = new sbyte[6];
        public sbyte[] SlideUnpitchTo = new sbyte[6];
    }

    public sealed class SngPhraseIteration
    {
        public int PhraseId;
        public float StartTime;
        public float EndTime;
    }

    public sealed class SngSection
    {
        public string Name = string.Empty;
        public int Number;
        public float StartTime;
        public float EndTime;
    }

    public sealed class SngNote
    {
        public SngNoteMask Mask;
        public float Time;
        public sbyte String;
        public sbyte Fret;
        public int ChordId;
        public int ChordNotesId;
        public int PhraseIterationId;
        public sbyte SlideTo;
        public sbyte SlideUnpitchTo;
        public sbyte AnchorFret;
        public sbyte AnchorWidth;
        public float Sustain;
        public float MaxBend;
    }

    /// <summary>How long a chord shape is held (Rocksmith draws the chord over this span).</summary>
    public sealed class SngHandShape
    {
        public int ChordId;
        public float StartTime;
        public float EndTime;
    }

    public sealed class SngLevel
    {
        public int Difficulty;
        public SngNote[] Notes = Array.Empty<SngNote>();
        public SngHandShape[] HandShapes = Array.Empty<SngHandShape>();
    }

    public sealed class RocksmithSng
    {
        private static readonly byte[] SngKeyPC =
        {
            0xCB, 0x64, 0x8D, 0xF3, 0xD1, 0x2A, 0x16, 0xBF, 0x71, 0x70, 0x14, 0x14, 0xE6, 0x96, 0x19, 0xEC,
            0x17, 0x1C, 0xCA, 0x5D, 0x2A, 0x14, 0x2E, 0x3E, 0x59, 0xDE, 0x7A, 0xDD, 0xA1, 0x8A, 0x3A, 0x30,
        };

        public SngBeat[] Beats = Array.Empty<SngBeat>();
        public SngPhrase[] Phrases = Array.Empty<SngPhrase>();
        public SngChord[] Chords = Array.Empty<SngChord>();
        public SngChordNotes[] ChordNotes = Array.Empty<SngChordNotes>();
        public SngPhraseIteration[] PhraseIterations = Array.Empty<SngPhraseIteration>();
        public SngSection[] Sections = Array.Empty<SngSection>();
        public SngLevel[] Levels = Array.Empty<SngLevel>();

        public sbyte CapoFret;
        public short[] Tuning = new short[6];
        public float SongLength;
        public float StartTime;
        public float FirstNoteTime;
        public int MaxDifficulty;

        /// <summary>Decrypts, decompresses and parses a packed (PC) SNG file.</summary>
        public static RocksmithSng FromPacked(byte[] packed)
        {
            return FromUnpacked(Unpack(packed));
        }

        public static byte[] Unpack(byte[] packed)
        {
            if (BitConverter.ToUInt32(packed, 0) != 0x4A)
                throw new InvalidDataException("Not a valid SNG file.");

            // uint32 magic, uint32 flags, 16-byte IV, then the AES-CTR payload.
            var iv = new byte[16];
            Buffer.BlockCopy(packed, 8, iv, 0, 16);
            var decrypted = DecryptCtr(packed, 24, packed.Length - 24, SngKeyPC, iv);

            // Decrypted payload: uint32 plain length, then zlib data (the trailing signature bytes are ignored).
            int plainLength = BitConverter.ToInt32(decrypted, 0);
            using var output = new MemoryStream(plainLength);
            var zlib = new byte[decrypted.Length - 4];
            Buffer.BlockCopy(decrypted, 4, zlib, 0, zlib.Length);
            if (!PsarcArchive.TryInflateZlib(zlib, output))
                throw new InvalidDataException("SNG payload could not be decompressed.");

            return output.ToArray();
        }

        public static RocksmithSng FromUnpacked(byte[] data)
        {
            using var reader = new BinaryReader(new MemoryStream(data), Encoding.UTF8);
            var sng = new RocksmithSng();

            sng.Beats = ReadArray(reader, r =>
            {
                var beat = new SngBeat
                {
                    Time = r.ReadSingle(),
                    Measure = r.ReadInt16(),
                    Beat = r.ReadInt16(),
                };
                r.ReadInt32(); // phrase iteration
                beat.IsFirstOfMeasure = (r.ReadInt32() & 1) != 0;
                return beat;
            });

            sng.Phrases = ReadArray(reader, r =>
            {
                var phrase = new SngPhrase
                {
                    Solo = r.ReadSByte() != 0,
                };
                r.ReadSByte(); // disparity
                phrase.Ignore = r.ReadSByte() != 0;
                r.ReadSByte(); // padding
                phrase.MaxDifficulty = r.ReadInt32();
                r.ReadInt32(); // iteration count
                phrase.Name = ReadFixedString(r, 32);
                return phrase;
            });

            sng.Chords = ReadArray(reader, r =>
            {
                var chord = new SngChord
                {
                    IsArpeggio = (r.ReadUInt32() & 1) != 0,
                };
                for (int i = 0; i < 6; i++) chord.Frets[i] = r.ReadSByte();
                for (int i = 0; i < 6; i++) chord.Fingers[i] = r.ReadSByte();
                for (int i = 0; i < 6; i++) r.ReadInt32(); // MIDI notes
                chord.Name = ReadFixedString(r, 32);
                return chord;
            });

            sng.ChordNotes = ReadArray(reader, r =>
            {
                var cn = new SngChordNotes();
                for (int i = 0; i < 6; i++) cn.Mask[i] = (SngNoteMask) r.ReadUInt32();
                for (int i = 0; i < 6; i++) cn.MaxBend[i] = ReadBendData32(r);
                for (int i = 0; i < 6; i++) cn.SlideTo[i] = r.ReadSByte();
                for (int i = 0; i < 6; i++) cn.SlideUnpitchTo[i] = r.ReadSByte();
                for (int i = 0; i < 6; i++) r.ReadInt16(); // vibrato
                return cn;
            });

            int vocalCount = reader.ReadInt32();
            for (int i = 0; i < vocalCount; i++)
            {
                reader.ReadSingle(); reader.ReadInt32(); reader.ReadSingle();
                ReadFixedString(reader, 48);
            }

            if (vocalCount > 0)
            {
                // Symbol headers, textures and definitions (only present for vocal arrangements)
                SkipArray(reader, 8 * 4);
                SkipArray(reader, 128 + 4 + 4 + 4 + 4);
                SkipArray(reader, 12 + 16 + 16);
            }

            sng.PhraseIterations = ReadArray(reader, r =>
            {
                var it = new SngPhraseIteration
                {
                    PhraseId = r.ReadInt32(),
                    StartTime = r.ReadSingle(),
                    EndTime = r.ReadSingle(),
                };
                r.ReadInt32(); r.ReadInt32(); r.ReadInt32(); // difficulty
                return it;
            });

            SkipArray(reader, 4 + 4 + 4 + 1 + 2 + 1); // phrase extra info

            // New linked difficulties: int32 level break, then an int32 array
            int nldCount = reader.ReadInt32();
            for (int i = 0; i < nldCount; i++)
            {
                reader.ReadInt32();
                int phraseCount = reader.ReadInt32();
                reader.BaseStream.Seek(phraseCount * 4, SeekOrigin.Current);
            }

            SkipArray(reader, 4 + 256); // actions
            SkipArray(reader, 4 + 256); // events
            SkipArray(reader, 4 + 4);   // tones
            SkipArray(reader, 4 + 4);   // DNAs

            sng.Sections = ReadArray(reader, r =>
            {
                var section = new SngSection
                {
                    Name = ReadFixedString(r, 32),
                    Number = r.ReadInt32(),
                    StartTime = r.ReadSingle(),
                    EndTime = r.ReadSingle(),
                };
                r.ReadInt32(); r.ReadInt32(); // phrase iteration range
                r.BaseStream.Seek(36, SeekOrigin.Current); // string mask
                return section;
            });

            sng.Levels = ReadArray(reader, ReadLevel);

            // Metadata
            reader.ReadDouble(); reader.ReadDouble(); reader.ReadDouble(); reader.ReadDouble();
            reader.ReadSingle(); // first beat length
            sng.StartTime = reader.ReadSingle();
            sng.CapoFret = reader.ReadSByte();
            ReadFixedString(reader, 32); // last conversion date
            reader.ReadInt16(); // part
            sng.SongLength = reader.ReadSingle();
            int tuningCount = reader.ReadInt32();
            sng.Tuning = new short[Math.Max(tuningCount, 6)];
            for (int i = 0; i < tuningCount; i++)
                sng.Tuning[i] = reader.ReadInt16();
            reader.ReadSingle();
            sng.FirstNoteTime = reader.ReadSingle();
            sng.MaxDifficulty = reader.ReadInt32();

            return sng;
        }

        private static SngLevel ReadLevel(BinaryReader r)
        {
            var level = new SngLevel { Difficulty = r.ReadInt32() };

            SkipArray(r, 4 * 4 + 1 + 3 + 4 + 4); // anchors
            SkipArray(r, 4 + 1 + 4 + 2 + 1);    // anchor extensions
            level.HandShapes = ReadArray(r, hr =>
            {
                var shape = new SngHandShape
                {
                    ChordId = hr.ReadInt32(),
                    StartTime = hr.ReadSingle(),
                    EndTime = hr.ReadSingle(),
                };
                hr.ReadSingle(); hr.ReadSingle(); // unknown
                return shape;
            });
            SkipArray(r, 4 + 4 * 4);            // arpeggios

            level.Notes = ReadArray(r, nr =>
            {
                var note = new SngNote
                {
                    Mask = (SngNoteMask) nr.ReadUInt32(),
                };
                nr.ReadUInt32(); // flags
                nr.ReadUInt32(); // hash
                note.Time = nr.ReadSingle();
                note.String = nr.ReadSByte();
                note.Fret = nr.ReadSByte();
                note.AnchorFret = nr.ReadSByte();
                note.AnchorWidth = nr.ReadSByte();
                note.ChordId = nr.ReadInt32();
                note.ChordNotesId = nr.ReadInt32();
                nr.ReadInt32(); // phrase id
                note.PhraseIterationId = nr.ReadInt32();
                nr.BaseStream.Seek(2 * 2 + 2 * 3, SeekOrigin.Current); // fingerprint ids, linked notes
                note.SlideTo = nr.ReadSByte();
                note.SlideUnpitchTo = nr.ReadSByte();
                nr.BaseStream.Seek(5, SeekOrigin.Current); // left hand, tap, pick direction, slap, pluck
                nr.ReadInt16(); // vibrato
                note.Sustain = nr.ReadSingle();
                note.MaxBend = nr.ReadSingle();
                SkipArray(nr, 4 + 4 + 4); // bend values
                return note;
            });

            SkipArray(r, 4); // average notes per iteration
            SkipArray(r, 4); // notes in iteration (excluding ignored)
            SkipArray(r, 4); // notes in iteration (all)
            return level;
        }

        /// <summary>Reads 32 bend values plus a used count; returns the largest bend step.</summary>
        private static float ReadBendData32(BinaryReader r)
        {
            float max = 0;
            var steps = new float[32];
            for (int i = 0; i < 32; i++)
            {
                r.ReadSingle(); // time
                steps[i] = r.ReadSingle();
                r.ReadInt32();  // unknown
            }
            int used = r.ReadInt32();
            for (int i = 0; i < used && i < 32; i++)
                max = Math.Max(max, steps[i]);
            return max;
        }

        private static T[] ReadArray<T>(BinaryReader reader, Func<BinaryReader, T> read)
        {
            int count = reader.ReadInt32();
            var items = new T[count];
            for (int i = 0; i < count; i++)
                items[i] = read(reader);
            return items;
        }

        private static void SkipArray(BinaryReader reader, int elementSize)
        {
            int count = reader.ReadInt32();
            reader.BaseStream.Seek((long) count * elementSize, SeekOrigin.Current);
        }

        private static string ReadFixedString(BinaryReader reader, int length)
        {
            var bytes = reader.ReadBytes(length);
            int end = Array.IndexOf(bytes, (byte) 0);
            return Encoding.UTF8.GetString(bytes, 0, end < 0 ? length : end);
        }

        /// <summary>AES-256 in CTR mode (big-endian counter), implemented over ECB.</summary>
        private static byte[] DecryptCtr(byte[] data, int offset, int count, byte[] key, byte[] iv)
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            using var encryptor = aes.CreateEncryptor(key, null);

            var result = new byte[count];
            var counter = (byte[]) iv.Clone();
            var keystream = new byte[16];

            for (int pos = 0; pos < count; pos += 16)
            {
                encryptor.TransformBlock(counter, 0, 16, keystream, 0);
                for (int i = 15; i >= 0; i--)
                {
                    if (++counter[i] != 0)
                        break;
                }

                int n = Math.Min(16, count - pos);
                for (int i = 0; i < n; i++)
                    result[pos + i] = (byte) (data[offset + pos + i] ^ keystream[i]);
            }

            return result;
        }
    }
}
