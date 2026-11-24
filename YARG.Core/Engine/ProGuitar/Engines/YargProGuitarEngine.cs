using YARG.Core.Chart;
using YARG.Core.Engine.Guitar;
using YARG.Core.Input;
using YARG.Core.Logging;

namespace YARG.Core.Engine.ProGuitar.Engines
{
    public class YargProGuitarEngine : ProGuitarEngine
    {
        public YargProGuitarEngine(InstrumentDifficulty<ProGuitarNote> chart, SyncTrack syncTrack,
            GuitarEngineParameters engineParameters, bool isBot)
            : base(chart, syncTrack, engineParameters, isBot)
        {
        }

        protected override void MutateStateWithInput(GameInput gameInput)
        {
            var action = gameInput.GetAction<ProGuitarAction>();

            if (action is ProGuitarAction.StarPower)
            {
                IsStarPowerInputActive = gameInput.Button;
            }
            else if (action <= ProGuitarAction.String6_Fret)
            {
                int stringIndex = (int) action;
                int fret = gameInput.Integer;
                if (HeldFrets[stringIndex] != fret)
                {
                    HeldFrets[stringIndex] = fret;
                    FretChangedStrings |= 1 << stringIndex;
                }
            }
            else if (action is >= ProGuitarAction.String1_Strum and <= ProGuitarAction.String6_Strum)
            {
                if (gameInput.Button)
                {
                    StrikeString(action - ProGuitarAction.String1_Strum, gameInput.Time);
                }
            }
        }

        private void StrikeString(int stringIndex, double time)
        {
            // A strike on a hammer-on/pull-off/tap that was already played by fretting belongs to that note
            if (HopoStrumGraceTimer.IsActive && !HopoStrumGraceTimer.IsExpired(time) &&
                (HopoGraceStrings & (1 << stringIndex)) != 0)
            {
                HopoGraceStrings &= ~(1 << stringIndex);
                OnStringStruck?.Invoke(stringIndex, HeldFrets[stringIndex]);
                return;
            }

            StruckStrings |= 1 << stringIndex;
            if (!StrumWindowTimer.IsActive)
            {
                StrumWindowTimer.Start(time);
            }

            OnStringStruck?.Invoke(stringIndex, HeldFrets[stringIndex]);
        }

        protected override void UpdateHitLogic(double time)
        {
            UpdateBot(time);
            UpdateStarPower();

            if (HopoStrumGraceTimer.IsActive && HopoStrumGraceTimer.IsExpired(CurrentTime))
            {
                HopoStrumGraceTimer.Disable(CurrentTime);
                HopoGraceStrings = 0;
            }

            if (NoteIndex < Notes.Count)
            {
                CheckForNoteHit();
            }

            // A strum window that closed without hitting anything was a wrong strum
            if (StrumWindowTimer.IsActive && StrumWindowTimer.IsExpired(CurrentTime))
            {
                if (StruckStrings != 0)
                {
                    Overstrum();
                }

                StruckStrings = 0;
                StrumWindowTimer.Disable(CurrentTime);
            }

            FretChangedStrings = 0;
            UpdateSustains();
        }

        protected override void CheckForNoteHit()
        {
            // Resolve notes that have passed out of the hit window
            ProGuitarNote? note = null;
            while (NoteIndex < Notes.Count)
            {
                var candidate = Notes[NoteIndex];
                if (IsNoteInWindow(candidate, out bool missed))
                {
                    note = candidate;
                    break;
                }

                if (!missed)
                {
                    // Not reached yet
                    return;
                }

                YargLogger.LogFormatTrace("Missed note (Index: {0}) at {1}", NoteIndex, CurrentTime);
                MissNote(candidate);
            }

            if (note == null)
            {
                return;
            }

            if (StruckStrings != 0)
            {
                double match = StruckMatchFraction(note);
                bool windowClosing = StrumWindowTimer.IsExpired(CurrentTime);

                // Every string right: hit straight away. Otherwise wait for the rest of the strum, then
                // accept it if enough of the chord was right.
                if (match >= 1.0 || (windowClosing && match >= ChordLeniency && match > 0))
                {
                    YargLogger.LogFormatTrace("Hit note (Index: {0}) at {1} with strum ({2:P0} of strings)",
                        NoteIndex, CurrentTime, match);
                    HitNote(note);
                    StruckStrings = 0;
                    StrumWindowTimer.Disable(CurrentTime, early: true);
                }

                return;
            }

            // Hammer-ons, pull-offs and taps can be played by fretting alone: on a combo for HOPOs, any time for taps
            if (FretChangedStrings != 0 && (note.IsTap || (note.IsHopo && EngineStats.Combo > 0)) &&
                CanNoteBeHit(note))
            {
                YargLogger.LogFormatTrace("Hit note (Index: {0}) at {1} by fretting", NoteIndex, CurrentTime);

                HopoGraceStrings = 0;
                foreach (var chordNote in note.AllNotes)
                {
                    HopoGraceStrings |= 1 << chordNote.String;
                }
                // Fretting often lands just before the note while the strum lands on it, so the grace
                // period runs from the note's time, not from when it was fretted
                HopoStrumGraceTimer.Start(System.Math.Max(CurrentTime, note.Time));

                HitNote(note);
            }
        }

        protected override void UpdateBot(double time)
        {
            if (!IsBot || NoteIndex >= Notes.Count)
            {
                return;
            }

            IsStarPowerInputActive = CanStarPowerActivate && !IsStarPowerInputActive;

            var note = Notes[NoteIndex];
            if (time < note.Time)
            {
                return;
            }

            // Fret and strike every string of the next note or chord
            foreach (var chordNote in note.AllNotes)
            {
                if (!chordNote.IsMuted)
                {
                    HeldFrets[chordNote.String] = chordNote.Fret;
                }
                FretChangedStrings |= 1 << chordNote.String;
                StrikeString(chordNote.String, time);
            }
        }
    }
}
