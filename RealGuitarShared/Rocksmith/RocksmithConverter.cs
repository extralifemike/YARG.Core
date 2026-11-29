using System;
using System.Collections.Generic;
using System.IO;

namespace YARG.Core.Chart.RealGuitar.Rocksmith
{
    /// <summary>
    /// Converts Rocksmith 2014 CDLC arrangements into <see cref="RealGuitarArrangement"/>s.
    /// </summary>
    public static class RocksmithConverter
    {
        /// <summary>Loads every guitar and bass arrangement from a CDLC .psarc file.</summary>
        public static List<RealGuitarArrangement> LoadPsarc(string path)
        {
            using var archive = new PsarcArchive(path);
            return LoadPsarc(archive);
        }

        public static List<RealGuitarArrangement> LoadPsarc(PsarcArchive archive)
        {
            var arrangements = new List<RealGuitarArrangement>();
            foreach (var manifest in RocksmithManifest.FindArrangements(archive))
            {
                if (string.IsNullOrEmpty(manifest.SngPath) || !archive.Contains(manifest.SngPath))
                    throw new InvalidDataException($"Arrangement '{manifest.ArrangementName}' has no SNG in the archive.");

                var sng = RocksmithSng.FromPacked(archive.Extract(manifest.SngPath));
                arrangements.Add(Convert(manifest, sng));
            }

            // Lead, Rhythm, Combo, Bass; main arrangements before bonus ones
            arrangements.Sort((a, b) => a.Type.CompareTo(b.Type));
            return arrangements;
        }

        public static RealGuitarArrangement Convert(RocksmithManifest manifest, RocksmithSng sng)
        {
            var arrangement = new RealGuitarArrangement
            {
                Name = manifest.ArrangementName,
                Type = GetArrangementType(manifest),
                SongName = manifest.SongName,
                ArtistName = manifest.ArtistName,
                SongLength = sng.SongLength > 0 ? sng.SongLength : manifest.SongLength,
                CentOffset = manifest.CentOffset,
                Capo = Math.Max(0, Math.Max(manifest.CapoFret, (int) sng.CapoFret)),
            };

            arrangement.StringCount = arrangement.IsBass ? 4 : 6;
            for (int i = 0; i < 6; i++)
                arrangement.TuningOffsets[i] = manifest.Tuning[i];

            foreach (var beat in sng.Beats)
            {
                arrangement.Beats.Add(new RealGuitarBeat
                {
                    Time = beat.Time,
                    IsMeasureStart = beat.IsFirstOfMeasure,
                });
            }

            foreach (var section in sng.Sections)
            {
                arrangement.Sections.Add(new RealGuitarSection
                {
                    Name = section.Name,
                    Time = section.StartTime,
                });
            }

            // Levels are stored sparsely: a level only contains notes for the phrases that reach it.
            var levelsByDifficulty = new Dictionary<int, SngLevel>();
            foreach (var level in sng.Levels)
                levelsByDifficulty[level.Difficulty] = level;

            var notesByIteration = new Dictionary<(int level, int iteration), List<SngNote>>();
            foreach (var level in sng.Levels)
            {
                foreach (var note in level.Notes)
                {
                    var key = (level.Difficulty, note.PhraseIterationId);
                    if (!notesByIteration.TryGetValue(key, out var list))
                        notesByIteration[key] = list = new List<SngNote>();
                    list.Add(note);
                }
            }

            for (int i = 0; i < sng.PhraseIterations.Length; i++)
            {
                var iteration = sng.PhraseIterations[i];
                var sngPhrase = sng.Phrases[iteration.PhraseId];

                var phrase = new RealGuitarPhrase
                {
                    Name = sngPhrase.Name,
                    StartTime = iteration.StartTime,
                    EndTime = iteration.EndTime,
                    IsSolo = sngPhrase.Solo,
                };

                for (int level = 0; level <= sngPhrase.MaxDifficulty; level++)
                {
                    var events = new List<RealGuitarEvent>();
                    if (notesByIteration.TryGetValue((level, i), out var sngNotes))
                    {
                        levelsByDifficulty.TryGetValue(level, out var sngLevel);
                        foreach (var sngNote in sngNotes)
                        {
                            var ev = ConvertNote(sng, sngNote);
                            if (ev.IsChord && sngLevel != null)
                                ev.HandShapeEnd = FindHandShapeEnd(sngLevel, ev.Time);
                            events.Add(ev);
                        }
                    }
                    phrase.Levels.Add(events);
                }

                arrangement.Phrases.Add(phrase);
            }

            return arrangement;
        }

        /// <summary>The end of the hand shape a chord at <paramref name="time"/> starts or sits in, or 0.</summary>
        private static double FindHandShapeEnd(SngLevel level, double time)
        {
            foreach (var shape in level.HandShapes)
            {
                if (shape.StartTime <= time + 0.002 && shape.EndTime > time + 0.002)
                    return shape.EndTime;
            }
            return 0;
        }

        private static RealGuitarEvent ConvertNote(RocksmithSng sng, SngNote sngNote)
        {
            var ev = new RealGuitarEvent
            {
                Time = sngNote.Time,
                Sustain = sngNote.Sustain,
                AnchorFret = Math.Max(0, (int) sngNote.AnchorFret),
                AnchorWidth = Math.Max(0, (int) sngNote.AnchorWidth),
            };

            if (sngNote.ChordId < 0)
            {
                ev.Notes.Add(new RealGuitarNote
                {
                    String = sngNote.String,
                    Fret = sngNote.Fret,
                    Techniques = ConvertMask(sngNote.Mask),
                    SlideToFret = GetSlideTarget(sngNote.SlideTo, sngNote.SlideUnpitchTo),
                    BendSteps = sngNote.MaxBend,
                });
                return ev;
            }

            var chord = sng.Chords[sngNote.ChordId];
            var chordNotes = sngNote.ChordNotesId >= 0 ? sng.ChordNotes[sngNote.ChordNotesId] : null;
            ev.ChordName = chord.Name;
            ev.IsArpeggio = chord.IsArpeggio;

            // Techniques written on the chord itself apply to every string in it
            var chordTechniques = ConvertMask(sngNote.Mask) & (RealGuitarTechnique.PalmMute |
                RealGuitarTechnique.FretHandMute | RealGuitarTechnique.Accent | RealGuitarTechnique.Ignore);

            for (int s = 0; s < 6; s++)
            {
                if (chord.Frets[s] < 0)
                    continue;

                var note = new RealGuitarNote
                {
                    String = s,
                    Fret = chord.Frets[s],
                    Techniques = chordTechniques,
                };

                if (chordNotes != null)
                {
                    note.Techniques |= ConvertMask(chordNotes.Mask[s]);
                    note.SlideToFret = GetSlideTarget(chordNotes.SlideTo[s], chordNotes.SlideUnpitchTo[s]);
                    note.BendSteps = chordNotes.MaxBend[s];
                }

                ev.Notes.Add(note);
            }

            return ev;
        }

        private static int GetSlideTarget(sbyte slideTo, sbyte slideUnpitchTo)
            => slideTo >= 0 ? slideTo : slideUnpitchTo >= 0 ? slideUnpitchTo : -1;

        private static RealGuitarTechnique ConvertMask(SngNoteMask mask)
        {
            var t = RealGuitarTechnique.None;
            if ((mask & SngNoteMask.HammerOn) != 0)       t |= RealGuitarTechnique.HammerOn;
            if ((mask & SngNoteMask.PullOff) != 0)        t |= RealGuitarTechnique.PullOff;
            if ((mask & SngNoteMask.Tap) != 0)            t |= RealGuitarTechnique.Tap;
            if ((mask & SngNoteMask.Slide) != 0)          t |= RealGuitarTechnique.Slide;
            if ((mask & SngNoteMask.UnpitchedSlide) != 0) t |= RealGuitarTechnique.UnpitchedSlide;
            if ((mask & SngNoteMask.Bend) != 0)           t |= RealGuitarTechnique.Bend;
            if ((mask & SngNoteMask.Vibrato) != 0)        t |= RealGuitarTechnique.Vibrato;
            if ((mask & SngNoteMask.PalmMute) != 0)       t |= RealGuitarTechnique.PalmMute;
            if ((mask & (SngNoteMask.FretHandMute | SngNoteMask.Mute)) != 0)
                t |= RealGuitarTechnique.FretHandMute;
            if ((mask & SngNoteMask.Harmonic) != 0)       t |= RealGuitarTechnique.Harmonic;
            if ((mask & SngNoteMask.PinchHarmonic) != 0)  t |= RealGuitarTechnique.PinchHarmonic;
            if ((mask & SngNoteMask.Tremolo) != 0)        t |= RealGuitarTechnique.Tremolo;
            if ((mask & SngNoteMask.Accent) != 0)         t |= RealGuitarTechnique.Accent;
            if ((mask & SngNoteMask.Slap) != 0)           t |= RealGuitarTechnique.Slap;
            if ((mask & SngNoteMask.Pluck) != 0)          t |= RealGuitarTechnique.Pop;
            if ((mask & SngNoteMask.Ignore) != 0)         t |= RealGuitarTechnique.Ignore;
            if ((mask & SngNoteMask.Child) != 0)          t |= RealGuitarTechnique.Linked;
            return t;
        }

        private static RealGuitarArrangementType GetArrangementType(RocksmithManifest manifest)
        {
            if (manifest.IsBass)
                return RealGuitarArrangementType.Bass;
            if (manifest.IsLead && manifest.IsRhythm)
                return RealGuitarArrangementType.Combo;
            if (manifest.IsRhythm)
                return RealGuitarArrangementType.Rhythm;
            if (manifest.IsLead)
                return RealGuitarArrangementType.Lead;

            string name = manifest.ArrangementName;
            if (name.IndexOf("bass", StringComparison.OrdinalIgnoreCase) >= 0)
                return RealGuitarArrangementType.Bass;
            if (name.IndexOf("rhythm", StringComparison.OrdinalIgnoreCase) >= 0)
                return RealGuitarArrangementType.Rhythm;
            if (name.IndexOf("combo", StringComparison.OrdinalIgnoreCase) >= 0)
                return RealGuitarArrangementType.Combo;
            return RealGuitarArrangementType.Lead;
        }
    }
}
