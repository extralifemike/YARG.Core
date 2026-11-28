using System;
using System.Collections.Generic;

namespace YARG.Core.Chart.RealGuitar
{
    /// <summary>
    /// Builds YARG pro guitar tracks from a <see cref="RealGuitarArrangement"/>.
    /// </summary>
    public static class RealGuitarTrackBuilder
    {
        /// <summary>
        /// The fraction of each phrase's maximum level used for each YARG difficulty.
        /// Expert is always the full transcription.
        /// </summary>
        public static readonly IReadOnlyDictionary<Difficulty, double> DifficultyFractions =
            new Dictionary<Difficulty, double>
            {
                { Difficulty.Beginner, 0.0 },
                { Difficulty.Easy, 0.25 },
                { Difficulty.Medium, 0.5 },
                { Difficulty.Hard, 0.75 },
                { Difficulty.Expert, 1.0 },
            };

        /// <summary>
        /// Builds a pro guitar or pro bass track.
        /// </summary>
        /// <param name="arrangement">The source arrangement.</param>
        /// <param name="instrument">A pro guitar or pro bass instrument (17 or 22 fret).</param>
        /// <param name="syncTrack">The sync track of the YARG song the arrangement is linked to.</param>
        /// <param name="timeOffset">
        /// Seconds added to every (scaled) source time to line it up with the YARG song's audio.
        /// </param>
        /// <param name="timeScale">
        /// Speed correction: YARG time = source time × timeScale + timeOffset.
        /// </param>
        public static InstrumentTrack<ProGuitarNote> Build(RealGuitarArrangement arrangement, Instrument instrument,
            SyncTrack syncTrack, double timeOffset = 0, double timeScale = 1)
        {
            if (instrument.ToNativeGameMode() != GameMode.ProGuitar)
                throw new ArgumentException($"Instrument {instrument} is not a pro guitar instrument!", nameof(instrument));

            var difficulties = new Dictionary<Difficulty, InstrumentDifficulty<ProGuitarNote>>();
            foreach (var (difficulty, fraction) in DifficultyFractions)
            {
                difficulties[difficulty] = BuildDifficulty(arrangement, instrument, difficulty, fraction,
                    syncTrack, timeOffset, timeScale);
            }

            return new InstrumentTrack<ProGuitarNote>(instrument, difficulties);
        }

        private static InstrumentDifficulty<ProGuitarNote> BuildDifficulty(RealGuitarArrangement arrangement,
            Instrument instrument, Difficulty difficulty, double fraction, SyncTrack syncTrack, double timeOffset,
            double timeScale)
        {
            var notes = new List<ProGuitarNote>();
            var phrases = new List<Phrase>();

            foreach (var ev in arrangement.GetEvents(fraction))
            {
                double time = ev.Time * timeScale + timeOffset;
                if (time < 0 || ev.Notes.Count == 0)
                    continue;

                uint tick = syncTrack.TimeToTick(time);
                uint tickLength = 0;
                double timeLength = 0;
                if (ev.Sustain > 0)
                {
                    timeLength = ev.Sustain * timeScale;
                    tickLength = syncTrack.TimeToTick(time + timeLength) - tick;
                }

                // Notes linked to the one before them on their string (a slide's landing note, a held note carried
                // on) extend that note instead of being played again
                var played = new List<RealGuitarNote>(ev.Notes.Count);
                foreach (var source in ev.Notes)
                {
                    if ((source.Techniques & RealGuitarTechnique.Linked) == 0 ||
                        !MergeIntoPrevious(notes, source, time, timeLength, syncTrack))
                    {
                        played.Add(source);
                    }
                }
                if (played.Count == 0)
                    continue;

                var type = GetNoteType(played[0].Techniques);

                // Separate notes struck at the same moment (double stops written as single notes) form one chord
                ProGuitarNote? parent = notes.Count > 0 && notes[^1].Tick == tick ? notes[^1] : null;
                foreach (var source in played)
                {
                    var note = new ProGuitarNote(source.String, source.Fret, type, ConvertTechniques(source.Techniques),
                        NoteFlags.None, time, timeLength, tick, tickLength)
                    {
                        SlideToFret = source.SlideToFret,
                        BendSteps = source.BendSteps,
                        ChordName = ev.ChordName,
                        AnchorFret = ev.AnchorFret,
                        AnchorWidth = ev.AnchorWidth,
                        HandShapeEnd = ev.HandShapeEnd > 0 ? ev.HandShapeEnd * timeScale + timeOffset : 0,
                    };

                    if (parent == null)
                    {
                        parent = note;
                        LinkParent(notes, parent);
                    }
                    else
                    {
                        note.PreviousNote = parent.PreviousNote;
                        parent.AddChildNote(note);
                    }
                }
            }

            // A held chord shape lasts until the next note at most (repeated strums restart it)
            for (int i = 0; i < notes.Count - 1; i++)
            {
                var chord = notes[i];
                if (chord.HandShapeEnd > 0 && chord.HandShapeEnd > notes[i + 1].Time)
                {
                    double end = notes[i + 1].Time;
                    foreach (var note in chord.AllNotes)
                        note.HandShapeEnd = end;
                }
            }

            // Solo phrases
            foreach (var phrase in arrangement.Phrases)
            {
                if (!phrase.IsSolo)
                    continue;

                double start = phrase.StartTime * timeScale + timeOffset;
                double end = phrase.EndTime * timeScale + timeOffset;
                if (end <= 0)
                    continue;

                uint startTick = syncTrack.TimeToTick(Math.Max(0, start));
                uint endTick = syncTrack.TimeToTick(end);
                phrases.Add(new Phrase(PhraseType.Solo, Math.Max(0, start), end - Math.Max(0, start),
                    startTick, endTick - startTick));
                MarkSolo(notes, startTick, endTick);
            }

            return new InstrumentDifficulty<ProGuitarNote>(instrument, difficulty, notes, phrases,
                new List<TextEvent>());
        }

        /// <summary>
        /// Extends the latest note on <paramref name="source"/>'s string to cover a note linked to it. Returns false
        /// if there's no such note still ringing (then the linked note is played as a note of its own).
        /// </summary>
        private static bool MergeIntoPrevious(List<ProGuitarNote> notes, RealGuitarNote source, double time,
            double timeLength, SyncTrack syncTrack)
        {
            ProGuitarNote? previous = null;
            for (int i = notes.Count - 1; i >= 0 && previous == null; i--)
            {
                if (notes[i].Time >= time - 0.001)
                    continue;
                foreach (var note in notes[i].AllNotes)
                {
                    if (note.String == source.String)
                    {
                        previous = note;
                        break;
                    }
                }
                // Only look back a little: anything older has long been let go of
                if (time - notes[i].Time > 4)
                    break;
            }
            if (previous == null || previous.Time + previous.TimeLength < time - 0.1)
                return false;

            // A slide on the earlier note happens over its own length, landing where this note starts
            if (previous.SlideToFret >= 0 && previous.SlideEndTime <= 0)
            {
                previous.SlideStartTime = previous.Time;
                previous.SlideEndTime = Math.Max(time, previous.Time + 0.01);
            }

            // A slide on this note slides the held note from here
            if (source.SlideToFret >= 0)
            {
                previous.SlideToFret = source.SlideToFret;
                previous.SlideStartTime = time;
                previous.SlideEndTime = time + Math.Max(timeLength, 0.01);
                previous.AddProFlags(ConvertTechniques(source.Techniques) &
                    (ProGuitarNoteFlags.Slide | ProGuitarNoteFlags.UnpitchedSlide));
            }

            // Bends and vibrato on the held part show on the note
            previous.AddProFlags(ConvertTechniques(source.Techniques) &
                (ProGuitarNoteFlags.Bend | ProGuitarNoteFlags.Vibrato));
            previous.BendSteps = Math.Max(previous.BendSteps, source.BendSteps);

            double end = Math.Max(previous.Time + previous.TimeLength, time + timeLength);
            previous.TimeLength = end - previous.Time;
            previous.TickLength = syncTrack.TimeToTick(end) - previous.Tick;
            return true;
        }

        private static void LinkParent(List<ProGuitarNote> notes, ProGuitarNote note)
        {
            if (notes.Count > 0)
            {
                var previous = notes[^1];
                previous.NextNote = note;
                foreach (var child in previous.ChildNotes)
                    child.NextNote = note;
                note.PreviousNote = previous;
            }

            notes.Add(note);
        }

        private static void MarkSolo(List<ProGuitarNote> notes, uint startTick, uint endTick)
        {
            ProGuitarNote? first = null;
            ProGuitarNote? last = null;
            foreach (var note in notes)
            {
                if (note.Tick < startTick || note.Tick >= endTick)
                    continue;

                first ??= note;
                last = note;
                foreach (var n in note.AllNotes)
                    n.ActivateFlag(NoteFlags.Solo);
            }

            if (first == null || last == null)
                return;

            foreach (var n in first.AllNotes)
                n.ActivateFlag(NoteFlags.SoloStart);
            foreach (var n in last.AllNotes)
                n.ActivateFlag(NoteFlags.SoloEnd);
        }

        private static ProGuitarNoteType GetNoteType(RealGuitarTechnique techniques)
        {
            if ((techniques & RealGuitarTechnique.Tap) != 0)
                return ProGuitarNoteType.Tap;
            if ((techniques & (RealGuitarTechnique.HammerOn | RealGuitarTechnique.PullOff)) != 0)
                return ProGuitarNoteType.Hopo;
            return ProGuitarNoteType.Strum;
        }

        private static ProGuitarNoteFlags ConvertTechniques(RealGuitarTechnique t)
        {
            var flags = ProGuitarNoteFlags.None;
            if ((t & RealGuitarTechnique.FretHandMute) != 0)   flags |= ProGuitarNoteFlags.Muted;
            if ((t & RealGuitarTechnique.PalmMute) != 0)       flags |= ProGuitarNoteFlags.PalmMute;
            if ((t & RealGuitarTechnique.Harmonic) != 0)       flags |= ProGuitarNoteFlags.Harmonic;
            if ((t & RealGuitarTechnique.PinchHarmonic) != 0)  flags |= ProGuitarNoteFlags.PinchHarmonic;
            if ((t & RealGuitarTechnique.Bend) != 0)           flags |= ProGuitarNoteFlags.Bend;
            if ((t & RealGuitarTechnique.PullOff) != 0)        flags |= ProGuitarNoteFlags.PullOff;
            if ((t & RealGuitarTechnique.Slide) != 0)          flags |= ProGuitarNoteFlags.Slide;
            if ((t & RealGuitarTechnique.UnpitchedSlide) != 0) flags |= ProGuitarNoteFlags.UnpitchedSlide;
            if ((t & RealGuitarTechnique.Vibrato) != 0)        flags |= ProGuitarNoteFlags.Vibrato;
            if ((t & RealGuitarTechnique.Accent) != 0)         flags |= ProGuitarNoteFlags.Accent;
            if ((t & RealGuitarTechnique.Tremolo) != 0)        flags |= ProGuitarNoteFlags.Tremolo;
            if ((t & RealGuitarTechnique.Slap) != 0)           flags |= ProGuitarNoteFlags.Slap;
            if ((t & RealGuitarTechnique.Pop) != 0)            flags |= ProGuitarNoteFlags.Pop;
            if ((t & RealGuitarTechnique.Ignore) != 0)         flags |= ProGuitarNoteFlags.Unscored;
            return flags;
        }

        /// <summary>
        /// Creates a sync track from the arrangement's own beat grid, for previewing the arrangement against
        /// its original audio (when it is not linked to a YARG song).
        /// </summary>
        public static SyncTrack CreateSyncTrack(RealGuitarArrangement arrangement, uint resolution = 480)
        {
            var tempos = new List<TempoChange>();
            var beats = arrangement.Beats;

            if (beats.Count < 2)
            {
                tempos.Add(new TempoChange(120, 0, 0));
                return new SyncTrack(resolution, tempos, new List<TimeSignatureChange>(), new List<Beatline>());
            }

            // Lead-in before the first beat counts as one beat
            uint tick = 0;
            if (beats[0].Time > 0)
            {
                tempos.Add(new TempoChange(60.0 / beats[0].Time, 0, 0));
                tick = resolution;
            }

            for (int i = 0; i < beats.Count; i++)
            {
                double length = i + 1 < beats.Count
                    ? beats[i + 1].Time - beats[i].Time
                    : beats[i].Time - beats[i - 1].Time;
                if (length <= 0)
                    continue;

                tempos.Add(new TempoChange(60.0 / length, beats[i].Time, tick));
                tick += resolution;
            }

            return new SyncTrack(resolution, tempos, new List<TimeSignatureChange>(), new List<Beatline>());
        }
    }
}
