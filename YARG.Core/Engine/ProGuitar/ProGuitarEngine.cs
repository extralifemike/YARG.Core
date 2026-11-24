using System;
using YARG.Core.Chart;
using YARG.Core.Engine.Guitar;
using YARG.Core.Logging;

namespace YARG.Core.Engine.ProGuitar
{
    /// <summary>
    /// Base engine for pro (real) guitar and bass: every note is a string and fret, chords are several strings
    /// struck together.
    /// </summary>
    /// <remarks>
    /// Input model (shared by a pro guitar controller, the bot, and real-guitar audio detection): each string has
    /// a held fret (0 = open) and can be struck. Strings struck within <see cref="GuitarEngineParameters.StrumLeniency"/>
    /// of each other count as one strum.
    /// <para>
    /// A chord is hit as soon as all of its strings were struck on the right frets, or, when the strum window
    /// closes, if at least <see cref="ChordLeniency"/> of them were. Muted notes accept any fret. Hammer-ons,
    /// pull-offs and taps can be hit by fretting alone.
    /// </para>
    /// Parameters and stats reuse the guitar types, so scoring, replays and results work as they do for guitar.
    /// </remarks>
    public abstract class ProGuitarEngine : BaseEngine<ProGuitarNote, GuitarEngineParameters, GuitarStats>
    {
        public const int STRING_COUNT = 6;

        public delegate void OverstrumEvent();
        public delegate void StringStruckEvent(int stringIndex, int fret);

        public OverstrumEvent? OnOverstrum;
        public StringStruckEvent? OnStringStruck;

        /// <summary>
        /// Fraction (0..1] of a chord's strings that must be right when the strum window closes. 1 requires every
        /// string, which suits a controller; real-guitar audio detection uses less, since quiet strings in a
        /// strummed chord are easily missed.
        /// </summary>
        public double ChordLeniency { get; set; } = 1.0;

        /// <summary>The fret held on each string (0 = open).</summary>
        protected readonly int[] HeldFrets = new int[STRING_COUNT];

        /// <summary>Bit per string: struck during the current strum window.</summary>
        protected int StruckStrings;

        /// <summary>Bit per string: fret changed since the last update (for hammer-ons, pull-offs and taps).</summary>
        protected int FretChangedStrings;

        protected EngineTimer StrumWindowTimer;

        /// <summary>
        /// After a hammer-on, pull-off or tap is played by fretting alone, strikes on its strings within
        /// <see cref="GuitarEngineParameters.HopoLeniency"/> belong to that note (the player strummed it anyway)
        /// and are not wrong strums.
        /// </summary>
        protected EngineTimer HopoStrumGraceTimer;
        protected int HopoGraceStrings;

        protected ProGuitarEngine(InstrumentDifficulty<ProGuitarNote> chart, SyncTrack syncTrack,
            GuitarEngineParameters engineParameters, bool isBot)
            : base(chart, syncTrack, engineParameters, false, isBot)
        {
            StrumWindowTimer = new EngineTimer("Strum Window", engineParameters.StrumLeniency);
            HopoStrumGraceTimer = new EngineTimer("HOPO Strum Grace", engineParameters.HopoLeniency);
            GetWaitCountdowns(Notes);
        }

        public int GetHeldFret(int stringIndex) => HeldFrets[stringIndex];

        public bool IsStringStruck(int stringIndex) => (StruckStrings & (1 << stringIndex)) != 0;

        protected override void GenerateQueuedUpdates(double nextTime)
        {
            base.GenerateQueuedUpdates(nextTime);

            if (StrumWindowTimer.IsActive && IsTimeBetween(StrumWindowTimer.EndTime, CurrentTime, nextTime))
            {
                QueueUpdateTime(StrumWindowTimer.EndTime, "Strum Window End");
            }

            if (HopoStrumGraceTimer.IsActive && IsTimeBetween(HopoStrumGraceTimer.EndTime, CurrentTime, nextTime))
            {
                QueueUpdateTime(HopoStrumGraceTimer.EndTime, "HOPO Strum Grace End");
            }
        }

        public override void Reset(bool keepCurrentButtons = false)
        {
            var frets = new int[STRING_COUNT];
            Array.Copy(HeldFrets, frets, STRING_COUNT);

            Array.Clear(HeldFrets, 0, STRING_COUNT);
            StruckStrings = 0;
            FretChangedStrings = 0;
            StrumWindowTimer.Reset();
            HopoStrumGraceTimer.Reset();
            HopoGraceStrings = 0;

            ActiveSustains.Clear();

            base.Reset(keepCurrentButtons);

            if (keepCurrentButtons)
            {
                Array.Copy(frets, HeldFrets, STRING_COUNT);
            }
        }

        /// <summary>Whether a string's held fret satisfies a note (muted notes accept any fret).</summary>
        protected bool IsFretCorrect(ProGuitarNote note) => note.IsMuted || HeldFrets[note.String] == note.Fret;

        /// <summary>Fraction of a chord's strings that were struck on the right fret this strum window.</summary>
        protected double StruckMatchFraction(ProGuitarNote parent)
        {
            int total = 0, correct = 0;
            foreach (var note in parent.AllNotes)
            {
                total++;
                if ((StruckStrings & (1 << note.String)) != 0 && IsFretCorrect(note))
                    correct++;
            }
            return total > 0 ? correct / (double) total : 0;
        }

        protected override bool CanNoteBeHit(ProGuitarNote note)
        {
            foreach (var chordNote in note.ParentOrSelf.AllNotes)
            {
                if (!IsFretCorrect(chordNote))
                    return false;
            }
            return true;
        }

        protected override bool CanSustainHold(ProGuitarNote note)
        {
            // A sustain holds while its string stays on the right fret
            return IsFretCorrect(note);
        }

        protected override void HitNote(ProGuitarNote note)
        {
            if (note.WasHit || note.WasMissed)
            {
                YargLogger.LogFormatTrace("Tried to hit/miss note twice (String: {0}, Fret: {1}, Index: {2})",
                    note.String, note.Fret, NoteIndex);
                return;
            }

            note.SetHitState(true, true);

            // Big rock ending notes only resolve here; the coda handles scoring
            if (CodaHasStarted && note.IsBigRockEnding)
            {
                SkipPreviousNotes(note);
                base.HitNote(note);
                return;
            }

            SkipPreviousNotes(note);

            if (note.IsStarPower)
            {
                if (EngineStats.IsStarPowerActive && EngineParameters.NoStarPowerOverlap)
                {
                    StripStarPower(note);
                }
                else if (note.IsStarPowerEnd)
                {
                    AwardStarPower(note);
                    EngineStats.StarPowerPhrasesHit++;
                }
            }

            IncrementCombo();
            EngineStats.IncrementNotesHit(note, CurrentTime);
            UpdateMultiplier();
            AddScore(note);

            foreach (var chordNote in note.AllNotes)
            {
                if (chordNote.IsSustain)
                    StartSustain(chordNote);
            }

            OnNoteHit?.Invoke(NoteIndex, note);
            base.HitNote(note);
        }

        protected override void MissNote(ProGuitarNote note)
        {
            if (note.WasHit || note.WasMissed)
            {
                YargLogger.LogFormatTrace("Tried to hit/miss note twice (String: {0}, Fret: {1}, Index: {2})",
                    note.String, note.Fret, NoteIndex);
                return;
            }

            if (CodaHasStarted && note.IsBigRockEnding)
            {
                note.SetHitState(true, true);
                base.HitNote(note);
                return;
            }

            note.SetMissState(true, true);

            if (note.IsStarPower)
            {
                StripStarPower(note);
            }

            ResetCombo();
            UpdateMultiplier();

            OnNoteMissed?.Invoke(NoteIndex, note);
            base.MissNote(note);
        }

        protected virtual void Overstrum()
        {
            // Nothing to punish before the first note, after the last one, or while waiting/in a coda
            if (NoteIndex == 0 || (NoteIndex >= Notes.Count && ActiveSustains.Count == 0) ||
                IsWaitCountdownActive || IsCodaActive)
            {
                return;
            }

            if (CodaHasStarted)
            {
                Codas[CurrentCodaIndex].Overhit();
            }

            YargLogger.LogFormatTrace("Overstrummed at {0}", CurrentTime);

            // Break all active sustains
            for (int i = 0; i < ActiveSustains.Count; i++)
            {
                var sustain = ActiveSustains[i];
                ActiveSustains.RemoveAt(i);
                i--;

                double finalScore = CalculateSustainPoints(ref sustain, CurrentTick);
                EngineStats.CommittedScore += (int) Math.Ceiling(finalScore);
                OnSustainEnd?.Invoke(sustain.Note, CurrentTime, sustain.HasFinishedScoring);
            }

            if (NoteIndex < Notes.Count && !Notes[NoteIndex].IsStarPowerStart)
            {
                StripStarPower(Notes[NoteIndex]);
            }

            ResetCombo();
            EngineStats.Overstrums++;
            UpdateMultiplier();

            OnOverstrum?.Invoke();
        }

        protected override void AddScore(ProGuitarNote note)
        {
            int notePoints = POINTS_PER_NOTE * (1 + note.ChildNotes.Count);
            EngineStats.NoteScore += notePoints;
            AddScore(notePoints);
        }

        protected override void UpdateMultiplier()
        {
            int previousMultiplier = EngineStats.ScoreMultiplier;
            base.UpdateMultiplier();
            int newMultiplier = EngineStats.ScoreMultiplier;

            // Rebase sustains when the multiplier changes so long sustains don't jump in points
            if (newMultiplier != previousMultiplier)
            {
                EngineStats.ScoreMultiplier = previousMultiplier;
                RebaseSustains(CurrentTick);
                EngineStats.ScoreMultiplier = newMultiplier;
            }
        }

        public override void SetSpeed(double speed)
        {
            base.SetSpeed(speed);
            StrumWindowTimer.SetSpeed(speed);
            HopoStrumGraceTimer.SetSpeed(speed);
        }

        protected sealed override (int, int) CalculateChartScores()
        {
            double baseScore = 0;
            double noteScore = 0;
            int combo = 0;
            foreach (var note in Notes)
            {
                if (note.IsBigRockEnding)
                    continue;

                int multiplier = Math.Min((combo / 10) + 1, BaseParameters.MaxMultiplier);
                double pointsForNote = POINTS_PER_NOTE * (1 + note.ChildNotes.Count);
                baseScore += multiplier * pointsForNote;
                noteScore += pointsForNote;

                foreach (var chordNote in note.AllNotes)
                {
                    double pointsForSustain = Math.Ceiling(chordNote.TickLength / TicksPerSustainPoint);
                    baseScore += multiplier * pointsForSustain;
                    noteScore += pointsForSustain;
                }

                combo++;
            }

            YargLogger.LogDebug($"[Pro Guitar] Base score: {baseScore}, Max Combo: {combo}");
            return ((int) Math.Round(baseScore), (int) Math.Round(noteScore));
        }

        protected override bool ProximalLaneForgivesInput(int inputNote, ProGuitarNote laneNote) => true;
    }
}
