using System;
using System.Threading;
using System.Collections.Generic;
using YARG.Core.Logging;

namespace YARG.Core.Engine.ProGuitar.Detection
{
    /// <summary>A note the chart expects next, with the pitch it should sound at.</summary>
    public readonly struct ExpectedNote
    {
        public readonly int String;
        public readonly int Fret;
        /// <summary>Sounding pitch as a (fractional) MIDI note: tuning, capo and cent offset applied.</summary>
        public readonly double Midi;

        public ExpectedNote(int stringIndex, int fret, double midi)
        {
            String = stringIndex;
            Fret = fret;
            Midi = midi;
        }
    }

    /// <summary>A chart note or chord the detector listens for.</summary>
    public sealed class ExpectedChord
    {
        /// <summary>Identifies the chord across updates (for example the chart note's index).</summary>
        public int Id;
        /// <summary>When it should be played, in the detector's time base (seconds).</summary>
        public double Time;
        /// <summary>When its longest sustain ends (equal to <see cref="Time"/> if it doesn't sustain).</summary>
        public double EndTime;
        /// <summary>Hammer-ons, pull-offs and taps sound without a pick attack.</summary>
        public bool NeedsNoAttack;
        public ExpectedNote[] Notes = Array.Empty<ExpectedNote>();
    }

    /// <summary>What the detector heard, as guitar controller input.</summary>
    public readonly struct DetectorOutput
    {
        public enum Kind : byte
        {
            /// <summary>Hold <see cref="Fret"/> on <see cref="String"/> (-1 releases it).</summary>
            Fret,
            /// <summary>Strike <see cref="String"/>.</summary>
            Strike,
        }

        public readonly double Time;
        public readonly Kind Type;
        public readonly int String;
        public readonly int Fret;
        /// <summary>The chord this belongs to (-1 for releases).</summary>
        public readonly int ChordId;

        public DetectorOutput(double time, Kind type, int stringIndex, int fret, int chordId)
        {
            Time = time;
            Type = type;
            String = stringIndex;
            Fret = fret;
            ChordId = chordId;
        }

        public override string ToString() => $"{Time:0.000} {Type} s{String} f{Fret} (chord {ChordId})";
    }

    /// <summary>
    /// Listens to a real guitar or bass and decides, chord by chord, whether the notes the chart expects were
    /// played. Based on the approach of feedBack's note detection plugin (MIT licensed,
    /// github.com/got-feedback/feedBack-plugin-notedetect): single notes are checked by pitch (YIN), chords by
    /// how much of the sound's energy sits at each expected string's pitch and harmonics, and a note only counts
    /// if it was picked (an onset) unless it is a hammer-on, pull-off or tap.
    /// </summary>
    /// <remarks>
    /// Feed it mono samples with <see cref="Process"/>; it reports what was heard as fret and strike inputs
    /// timed at the pick attack, which the pro guitar engine then scores like a controller. Not thread safe:
    /// call everything from one thread, except <see cref="SetExpected"/>, which may be called from another.
    /// </remarks>
    public sealed class RealGuitarNoteDetector
    {
        // Analysis sizes: a 4096-sample window resolves low bass (low E is ~24 ms a period, and chords need the
        // frequency resolution); the analysis runs every hop.
        private const int WINDOW = 4096;
        private const int PITCH_WINDOW = 2048;
        private const int HOP = 256;

        private const double MIN_FREQUENCY = 35;   // below a 5-string bass's low B (~31 Hz) is noise
        private const double MAX_FREQUENCY = 1400; // above the 24th fret of high E

        /// <summary>Fraction of a chord's strings that must be heard ringing for the chord to count.</summary>
        public double ChordLeniency = 0.75;
        /// <summary>How far off pitch (in semitones) a single note may be and still count.</summary>
        public double PitchTolerance = 0.5;
        /// <summary>Seconds before a chart note that playing it still counts.</summary>
        public double EarlyWindow = 0.2;
        /// <summary>Seconds after a chart note that playing it still counts.</summary>
        public double LateWindow = 0.25;
        /// <summary>Level (dBFS) below which the input is treated as silence.</summary>
        public double NoiseGateDb = -55;
        /// <summary>Rise in level (dB) over the recent minimum that counts as a pick attack.</summary>
        public double OnsetRiseDb = 4.5;
        /// <summary>A string's share of the sound's energy above which it counts as ringing.</summary>
        public double StringEnergyShare = 0.03;
        /// <summary>
        /// Share of the sound's energy that must sit at the chord's notes and their harmonics. Other notes ringing
        /// louder than this (a chord played in the wrong place, open strings strummed) mean the wrong chord.
        /// </summary>
        public double ChordPurity = 0.87;
        /// <summary>How long a strum takes to cross the strings (seconds): chords are judged once it has.</summary>
        public double StrumTime = 0.045;
        /// <summary>How long after a pick attack (seconds) the notes may be recognised.</summary>
        public double MatchAfterAttack = 0.17;
        /// <summary>A sustained note is released after its pitch has been gone this long (seconds).</summary>
        public double ReleaseAfter = 0.3;

        public readonly int SampleRate;

        // Audio history
        private readonly float[] _ring = new float[WINDOW];
        private int _ringPosition;
        private long _samplesSeen;
        private int _sinceHop;

        // Analysis buffers
        private readonly float[] _window = new float[WINDOW];
        private readonly float[] _hann = new float[WINDOW];
        private readonly float[] _real = new float[WINDOW];
        private readonly float[] _imag = new float[WINDOW];
        private readonly float[] _power = new float[WINDOW / 2];
        private readonly float[] _yin = new float[WINDOW / 2];
        private bool _spectrumValid;
        private long _hopCount;

        // Onsets
        private readonly Queue<(double Time, double Db)> _levels = new();
        private double _lastOnsetTime = double.NegativeInfinity;
        private double _lastOnsetUsed = double.NegativeInfinity;
        private double _previousHopDb = -120;

        // Chart
        private volatile ExpectedChord[] _expected = Array.Empty<ExpectedChord>();
        private readonly HashSet<int> _resolved = new();

        // Why chords were missed, for the log: the best try at each chord while it could still be hit
        private readonly Dictionary<int, (int Ringing, int Needed, bool Attack, string Missing)> _chordTries = new();
        private readonly HashSet<int> _missReported = new();
        private int _missLogs;
        private const int MAX_MISS_LOGS = 60;
        private int _lastRinging;
        private string _lastMissing = string.Empty;
        private readonly Dictionary<int, double> _bestPurity = new();
        private readonly Dictionary<int, (double Attack, int Mask)> _heardSincePick = new();
        private readonly List<double> _hitPurities = new();

        // Sustains being held: string → (fret, midi, end time, last time heard)
        private readonly Dictionary<int, (int Fret, double Midi, double End, double LastHeard)> _held = new();

        /// <summary>The level (dBFS) of the most recent hop, for an input meter.</summary>
        public double CurrentLevelDb { get; private set; } = -120;

        /// <summary>The pitch (MIDI) heard in the most recent analysis, or NaN.</summary>
        public double CurrentMidi { get; private set; } = double.NaN;

        // Tuner: while a target is set, the pitch near it is measured every few hops
        private double _tunerTarget = double.NaN;
        private int _tunerHop;

        /// <summary>
        /// The string the tuner is listening for (MIDI, fractional), or NaN when not tuning. Thread safe enough:
        /// the analysis thread only reads it.
        /// </summary>
        public double TunerTarget
        {
            get => Interlocked.CompareExchange(ref _tunerTarget, 0, 0);
            set => Interlocked.Exchange(ref _tunerTarget, value);
        }

        private double _tunerMidi = double.NaN;

        /// <summary>The pitch (MIDI, fractional) heard near <see cref="TunerTarget"/>, or NaN if none.</summary>
        public double TunerMidi
        {
            get => Interlocked.CompareExchange(ref _tunerMidi, 0, 0);
            private set => Interlocked.Exchange(ref _tunerMidi, value);
        }

        public RealGuitarNoteDetector(int sampleRate)
        {
            SampleRate = sampleRate;
            for (int i = 0; i < WINDOW; i++)
                _hann[i] = (float) (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (WINDOW - 1)));
        }

        /// <summary>Replaces the chords listened for (the next few seconds of the chart). Thread safe.</summary>
        public void SetExpected(ExpectedChord[] chords) => _expected = chords;

        /// <summary>Forgets everything heard (after a seek, restart or pause).</summary>
        public void Reset()
        {
            Array.Clear(_ring, 0, _ring.Length);
            _ringPosition = 0;
            _samplesSeen = 0;
            _sinceHop = 0;
            _levels.Clear();
            _lastOnsetTime = double.NegativeInfinity;
            _lastOnsetUsed = double.NegativeInfinity;
            _previousHopDb = -120;
            _resolved.Clear();
            _held.Clear();
            _chordTries.Clear();
            _heardSincePick.Clear();
            _bestPurity.Clear();
        }

        /// <summary>
        /// Adds samples that end at <paramref name="endTime"/> (in the same time base as the expected chords) and
        /// appends anything heard to <paramref name="outputs"/>.
        /// </summary>
        public void Process(ReadOnlySpan<float> samples, double endTime, List<DetectorOutput> outputs)
        {
            for (int i = 0; i < samples.Length; i++)
            {
                _ring[_ringPosition] = samples[i];
                _ringPosition = (_ringPosition + 1) % WINDOW;
                _samplesSeen++;

                if (++_sinceHop >= HOP)
                {
                    _sinceHop = 0;
                    double hopEnd = endTime - (samples.Length - 1 - i) / (double) SampleRate;
                    Analyze(hopEnd, outputs);
                }
            }
        }

        // ------------------------------------------------------------------------------------------------

        private void Analyze(double time, List<DetectorOutput> outputs)
        {
            _spectrumValid = false;
            CopyWindow();

            // Level and pick attacks, from the newest hop
            double db = LevelDb(WINDOW - HOP, HOP);
            CurrentLevelDb = db;
            DetectOnset(time, db);

            UpdateHeldNotes(time, db, outputs);

            if (_samplesSeen < PITCH_WINDOW || db < NoiseGateDb)
            {
                CurrentMidi = double.NaN;
                TunerMidi = double.NaN;
                return;
            }

            double tunerTarget = TunerTarget;
            if (!double.IsNaN(tunerTarget) && (++_tunerHop & 3) == 0)
            {
                // Fold octave slips back next to the target, so the tuner's needle doesn't jump
                double midi = DetectPitch(tunerTarget);
                if (!double.IsNaN(midi))
                {
                    while (midi - tunerTarget > 6) midi -= 12;
                    while (tunerTarget - midi > 6) midi += 12;
                }
                TunerMidi = midi;
            }

            // The analysis window is centred about half a pitch window before now
            double analysisTime = time - PITCH_WINDOW / 2.0 / SampleRate;

            // Checking chords every other hop (~10 ms at 48 kHz) is plenty and halves the cost
            if ((++_hopCount & 1) != 0)
                return;

            var chords = _expected;
            foreach (var chord in chords)
            {
                if (_resolved.Contains(chord.Id) || chord.Notes.Length == 0)
                    continue;
                if (analysisTime < chord.Time - EarlyWindow - PITCH_WINDOW / (double) SampleRate)
                    break; // the rest are later still
                if (analysisTime > chord.Time + LateWindow + PITCH_WINDOW / (double) SampleRate)
                {
                    ReportMiss(chord);
                    continue; // too late for this one
                }

                // Picked notes need a fresh attack near the chart time
                double attack = _lastOnsetTime;
                if (!chord.NeedsNoAttack)
                {
                    // Judged in the moments after the pick: as a strum rings out the high strings fade first, and
                    // what's left (often open low strings) can fit a different chord
                    if (attack <= _lastOnsetUsed || attack < chord.Time - EarlyWindow || attack > chord.Time + LateWindow ||
                        time - attack > MatchAfterAttack)
                    {
                        if (chord.Notes.Length > 1 && !_chordTries.ContainsKey(chord.Id))
                            _chordTries[chord.Id] = (0, chord.Notes.Length, false, "");
                        continue;
                    }
                }

                // Chords: the strings heard since the pick count, but the chord is only judged once the whole strum
                // has arrived (the first strings alone can fit another chord)
                bool strumming = !chord.NeedsNoAttack && chord.Notes.Length > 1 && time - attack < StrumTime;
                if (!Matches(chord, chord.NeedsNoAttack ? double.NaN : attack, strumming))
                {
                    if (strumming)
                        continue;
                    if (chord.Notes.Length > 1)
                    {
                        int needed = (int) Math.Ceiling(chord.Notes.Length * ChordLeniency - 1e-9);
                        if (!_chordTries.TryGetValue(chord.Id, out var best) || !best.Attack || _lastRinging >= best.Ringing)
                            _chordTries[chord.Id] = (_lastRinging, needed, true, _lastMissing);
                    }
                    continue;
                }

                double hitTime = chord.NeedsNoAttack || attack <= _lastOnsetUsed
                    ? Math.Max(analysisTime, chord.Time - EarlyWindow)
                    : attack;
                if (!chord.NeedsNoAttack)
                    _lastOnsetUsed = attack;

                _resolved.Add(chord.Id);
                foreach (var note in chord.Notes)
                {
                    outputs.Add(new DetectorOutput(hitTime, DetectorOutput.Kind.Fret, note.String, note.Fret, chord.Id));
                    _held.Remove(note.String);
                }
                foreach (var note in chord.Notes)
                {
                    outputs.Add(new DetectorOutput(hitTime, DetectorOutput.Kind.Strike, note.String, note.Fret, chord.Id));
                    if (chord.EndTime > chord.Time)
                        _held[note.String] = (note.Fret, note.Midi, chord.EndTime, time);
                }
                break; // one chord per hop
            }

            // Keep the resolved set small
            if (_resolved.Count > 512)
            {
                var live = new HashSet<int>();
                foreach (var chord in chords)
                    live.Add(chord.Id);
                _resolved.IntersectWith(live);
            }
        }

        private bool Matches(ExpectedChord chord, double attack, bool strumming)
        {
            if (chord.Notes.Length == 1)
            {
                var note = chord.Notes[0];
                double midi = DetectPitch(note.Midi);
                CurrentMidi = midi;
                if (!double.IsNaN(midi))
                {
                    // Accept octave errors: the detector sometimes locks onto the 2nd harmonic (or a sub-octave)
                    double error = midi - note.Midi;
                    foreach (double octave in new[] { 0.0, -12.0, 12.0 })
                    {
                        if (Math.Abs(error + octave) <= PitchTolerance)
                            return true;
                    }
                }

                // A clear pitch that isn't this note is a wrong note
                if (!double.IsNaN(midi))
                    return false;

                // No clear pitch (weak fundamental on bass, noisy signal): fall back to the energy check, as long as
                // most of the sound is this note
                if (!IsRinging(note.Midi, StringEnergyShare * 3))
                    return false;
                double notePurity = ExplainedShare(chord);
                NotePurity(chord, notePurity);
                return notePurity >= ChordPurity;
            }

            // Strings heard ringing since this pick (a string clear at the attack can sink into the mix later)
            int heardMask = 0;
            if (!double.IsNaN(attack) && _heardSincePick.TryGetValue(chord.Id, out var previous) && previous.Attack == attack)
                heardMask = previous.Mask;
            int ringing = 0;
            string missing = string.Empty;
            for (int i = 0; i < chord.Notes.Length && i < 31; i++)
            {
                var note = chord.Notes[i];
                if ((heardMask & (1 << i)) != 0 || IsRinging(note.Midi, StringEnergyShare, chord))
                {
                    heardMask |= 1 << i;
                    ringing++;
                }
                else
                {
                    missing += (missing.Length > 0 ? "," : "") + $"s{note.String}f{note.Fret}";
                }
            }
            if (!double.IsNaN(attack))
            {
                _heardSincePick[chord.Id] = (attack, heardMask);
                if (_heardSincePick.Count > 256)
                    _heardSincePick.Clear();
            }
            if (strumming)
                return false;
            _lastRinging = ringing;
            _lastMissing = missing.Length > 0 ? "not heard: " + missing : "";
            if (ringing < Math.Ceiling(chord.Notes.Length * ChordLeniency - 1e-9))
                return false;

            // The right notes are there; now make sure other notes aren't (most chords "contain" open strings'
            // octaves and harmonics, so a wrong chord can pass the check above)
            double purity = ExplainedShare(chord);
            NotePurity(chord, purity);
            if (purity < ChordPurity)
            {
                _lastMissing = $"other notes ringing (best {_bestPurity[chord.Id] * 100:0}% of the sound fit, needed {ChordPurity * 100:0}%)";
                return false;
            }
            RecordHitPurity(purity);
            return true;
        }

        private void NotePurity(ExpectedChord chord, double purity)
        {
            if (!_bestPurity.TryGetValue(chord.Id, out double best) || purity > best)
                _bestPurity[chord.Id] = purity;
            if (_bestPurity.Count > 256)
                _bestPurity.Clear();
        }

        /// <summary>Logs how well chords that counted fit, every 20 chords, so the threshold can be tuned.</summary>
        private void RecordHitPurity(double purity)
        {
            _hitPurities.Add(purity);
            if (_hitPurities.Count < 20)
                return;
            _hitPurities.Sort();
            YargLogger.LogFormatInfo("Real guitar: last 20 chords fit {0:0}% at worst, {1:0}% typically",
                _hitPurities[0] * 100, _hitPurities[_hitPurities.Count / 2] * 100);
            _hitPurities.Clear();
        }

        // ------------------------------------------------------------------------------------------------
        // Held notes

        private void UpdateHeldNotes(double time, double db, List<DetectorOutput> outputs)
        {
            if (_held.Count == 0)
                return;

            List<int>? release = null;
            List<(int String, (int, double, double, double) Value)>? heard = null;
            foreach (var pair in _held)
            {
                var (fret, midi, end, lastHeard) = pair.Value;
                if (time >= end)
                {
                    (release ??= new List<int>()).Add(pair.Key); // finished: nothing to send
                    continue;
                }

                bool ringing = db >= NoiseGateDb && IsRinging(midi, StringEnergyShare);
                if (ringing)
                {
                    (heard ??= new()).Add((pair.Key, (fret, midi, end, time)));
                }
                else if (time - lastHeard >= ReleaseAfter)
                {
                    outputs.Add(new DetectorOutput(time, DetectorOutput.Kind.Fret, pair.Key, -1, -1));
                    (release ??= new List<int>()).Add(pair.Key);
                }
            }

            if (heard != null)
            {
                foreach (var (stringIndex, value) in heard)
                    _held[stringIndex] = value;
            }
            if (release != null)
            {
                foreach (int stringIndex in release)
                    _held.Remove(stringIndex);
            }
        }

        // ------------------------------------------------------------------------------------------------
        // Level and onsets

        private void CopyWindow()
        {
            // Oldest sample first
            int first = WINDOW - _ringPosition;
            Array.Copy(_ring, _ringPosition, _window, 0, first);
            Array.Copy(_ring, 0, _window, first, _ringPosition);
        }

        private double LevelDb(int start, int count)
        {
            double sum = 0;
            for (int i = start; i < start + count; i++)
                sum += _window[i] * (double) _window[i];
            double rms = Math.Sqrt(sum / count);
            return rms > 1e-9 ? 20 * Math.Log10(rms) : -120;
        }

        private void DetectOnset(double time, double db)
        {
            // Minimum level over the last 120 ms: a pick attack rises well above it
            _levels.Enqueue((time, db));
            while (_levels.Count > 0 && _levels.Peek().Time < time - 0.12)
                _levels.Dequeue();

            double minimum = db;
            foreach (var (_, level) in _levels)
                minimum = Math.Min(minimum, level);

            bool rising = db - _previousHopDb >= OnsetRiseDb * 0.25;
            if (db >= NoiseGateDb && db - minimum >= OnsetRiseDb && rising && time - _lastOnsetTime > 0.05)
            {
                // Time the attack at the start of this hop
                _lastOnsetTime = time - HOP / (double) SampleRate;
            }
            _previousHopDb = db;
        }

        // ------------------------------------------------------------------------------------------------
        // Pitch (YIN, de Cheveigné & Kawahara 2002)

        /// <summary>
        /// The pitch (MIDI) of the newest pitch window, searching about an octave either side of the expected
        /// pitch (which keeps the cost down), or NaN if no clear pitch.
        /// </summary>
        private double DetectPitch(double expectedMidi)
        {
            const double threshold = 0.15;
            double expectedPeriod = SampleRate / (440 * Math.Pow(2, (expectedMidi - 69) / 12));

            // Low notes (bass) need a longer window to fit two periods
            int pitchWindow = expectedPeriod * 1.3 > PITCH_WINDOW / 2 ? WINDOW : PITCH_WINDOW;
            int start = WINDOW - pitchWindow;
            int half = pitchWindow / 2;
            int minLag = Math.Max(2, (int) Math.Max(SampleRate / MAX_FREQUENCY, expectedPeriod / 2.3));
            int maxLag = Math.Min(half - 1, (int) Math.Min(SampleRate / MIN_FREQUENCY, expectedPeriod * 2.3));
            if (maxLag <= minLag)
                return double.NaN;

            _yin[0] = 1;
            double running = 0;
            for (int lag = 1; lag <= maxLag; lag++)
            {
                double sum = 0;
                for (int i = 0; i < half; i++)
                {
                    double delta = _window[start + i] - _window[start + i + lag];
                    sum += delta * delta;
                }
                running += sum;
                _yin[lag] = running > 0 ? (float) (sum * lag / running) : 1f;
            }

            int best = -1;
            for (int lag = minLag; lag <= maxLag; lag++)
            {
                if (_yin[lag] < threshold)
                {
                    while (lag + 1 <= maxLag && _yin[lag + 1] < _yin[lag])
                        lag++;
                    best = lag;
                    break;
                }
            }
            if (best < 0)
                return double.NaN;

            // Parabolic interpolation around the dip
            double refined = best;
            if (best > 1 && best < maxLag)
            {
                double a = _yin[best - 1], b = _yin[best], c = _yin[best + 1];
                double denominator = a - 2 * b + c;
                if (Math.Abs(denominator) > 1e-12)
                    refined = best + 0.5 * (a - c) / denominator;
            }

            double frequency = SampleRate / refined;
            return 69 + 12 * Math.Log(frequency / 440, 2);
        }

        // ------------------------------------------------------------------------------------------------
        // Spectrum and per-string energy

        /// <summary>
        /// Whether a pitch is ringing: enough of the sound's energy is at it and its harmonics, and more than at
        /// the notes a semitone either side (so a chord played a fret off doesn't count).
        /// </summary>
        private bool IsRinging(double midi, double minimumShare, ExpectedChord? chord = null)
        {
            double share = StringShare(midi, 1);
            if (share < minimumShare)
                return false;

            // Compare against the neighbours on harmonics high enough that a semitone spans a few frequency bins
            // (low fundamentals sit too close together to tell apart)
            double binWidth = SampleRate / (double) WINDOW;
            double f0 = 440 * Math.Pow(2, (midi - 69) / 12);
            int firstResolved = Math.Max(1, (int) Math.Ceiling(2.5 * binWidth / (f0 * (Math.Pow(2, 1 / 12.0) - 1))));
            double own = StringShare(midi, firstResolved);

            // In a chord, a neighbour a semitone away is often another string's note or one of its harmonics
            // (B and C in Cmaj7; F# is the 3rd harmonic of B in G major): that's the chord ringing, not this note
            // being played a fret off, so such neighbours aren't compared against
            bool below = chord == null || !ChordCovers(chord, midi - 1);
            bool above = chord == null || !ChordCovers(chord, midi + 1);
            if (!below && !above)
                return true;
            double neighbours = Math.Max(below ? StringShare(midi - 1, firstResolved) : 0,
                above ? StringShare(midi + 1, firstResolved) : 0);
            return own > neighbours * 1.15;
        }

        private void ReportMiss(ExpectedChord chord)
        {
            if (chord.Notes.Length < 2 || _resolved.Contains(chord.Id) || !_missReported.Add(chord.Id) ||
                _missLogs >= MAX_MISS_LOGS)
            {
                return;
            }
            _missLogs++;

            if (!_chordTries.TryGetValue(chord.Id, out var tried))
            {
                YargLogger.LogFormatInfo("Real guitar: missed chord at {0:0.00}s: nothing played near it", chord.Time);
            }
            else if (!tried.Attack)
            {
                YargLogger.LogFormatInfo("Real guitar: missed chord at {0:0.00}s: no strum heard within the timing window",
                    chord.Time);
            }
            else
            {
                YargLogger.LogFormatInfo<double, int, int, int, string>("Real guitar: missed chord at {0:0.00}s: {1} of {2} strings heard (needed {3}); {4}",
                    chord.Time, tried.Ringing, chord.Notes.Length, tried.Needed, tried.Missing);
            }
            _chordTries.Remove(chord.Id);
        }

        /// <summary>Whether <paramref name="midi"/> is (within a quarter tone) a note of the chord or one of its first
        /// six harmonics.</summary>
        private static bool ChordCovers(ExpectedChord chord, double midi)
        {
            foreach (var note in chord.Notes)
            {
                for (int harmonic = 1; harmonic <= 6; harmonic++)
                {
                    double pitch = note.Midi + 12 * Math.Log(harmonic, 2);
                    double distance = midi - pitch;
                    // the same pitch class an octave or two up counts too (octave strings / harmonics)
                    distance -= 12 * Math.Round(distance / 12);
                    if (Math.Abs(distance) < 0.5)
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Share of the sound (60 Hz–1.5 kHz, by spectral peak) that sits at the chord's notes or their harmonics.
        /// </summary>

        // Peaks fainter than this (relative to the loudest) are ignored: hiss, pick noise
        private const double PeakFloor = 0.02;

        private double ExplainedShare(ExpectedChord chord)
        {
            EnsureSpectrum();

            // Spectral peaks, their frequency refined between bins, each checked against the chord's harmonics:
            // far sharper than summing bins (at the low end a bin is wider than a semitone)
            double binWidth = SampleRate / (double) WINDOW;
            int low = Math.Max(2, (int) (60 / binWidth));
            int high = Math.Min(_power.Length - 2, (int) (1500 / binWidth));
            double strongest = 0;
            for (int bin = low; bin <= high; bin++)
                strongest = Math.Max(strongest, _power[bin]);
            if (strongest <= 0)
                return 0;

            double total = 0, explained = 0;
            for (int bin = low; bin <= high; bin++)
            {
                float p = _power[bin];
                if (p < strongest * PeakFloor || p < _power[bin - 1] || p < _power[bin + 1])
                    continue;

                // Parabolic interpolation on log power
                double a = Math.Log(_power[bin - 1] + 1e-20), b = Math.Log(p + 1e-20), c = Math.Log(_power[bin + 1] + 1e-20);
                double denominator = a - 2 * b + c;
                double offset = Math.Abs(denominator) > 1e-12 ? 0.5 * (a - c) / denominator : 0;
                double frequency = (bin + offset) * binWidth;
                double energy = p + _power[bin - 1] + _power[bin + 1];
                total += energy;
                if (FitsChord(chord, frequency))
                    explained += energy;
            }
            return total > 0 ? explained / total : 0;
        }

        /// <summary>Whether a frequency is (within 35 cents) one of the chord's notes or their first 12 harmonics.</summary>
        private static bool FitsChord(ExpectedChord chord, double frequency)
        {
            double midi = 69 + 12 * Math.Log(frequency / 440, 2);
            foreach (var note in chord.Notes)
            {
                for (int harmonic = 1; harmonic <= 12; harmonic++)
                {
                    if (Math.Abs(midi - (note.Midi + 12 * Math.Log(harmonic, 2))) < 0.35)
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Share of the sound's energy (35 Hz–5 kHz) at a pitch's fundamental and first harmonics, each within
        /// a quarter tone.
        /// </summary>
        private double StringShare(double midi, int firstHarmonic)
        {
            EnsureSpectrum();

            double binWidth = SampleRate / (double) WINDOW;
            int low = (int) (MIN_FREQUENCY / binWidth);
            int high = Math.Min(_power.Length - 1, (int) (5000 / binWidth));
            double total = 0;
            for (int bin = low; bin <= high; bin++)
                total += _power[bin];
            if (total <= 0)
                return 0;

            double f0 = 440 * Math.Pow(2, (midi - 69) / 12);
            double energy = 0;
            for (int harmonic = firstHarmonic; harmonic < firstHarmonic + 4; harmonic++)
            {
                double frequency = f0 * harmonic;
                double spread = frequency * (Math.Pow(2, 0.5 / 12) - 1); // a quarter tone either side
                int from = Math.Max(low, (int) Math.Floor((frequency - spread) / binWidth));
                int to = Math.Min(high, (int) Math.Ceiling((frequency + spread) / binWidth));
                for (int bin = from; bin <= to; bin++)
                    energy += _power[bin];
            }
            return energy / total;
        }

        private void EnsureSpectrum()
        {
            if (_spectrumValid)
                return;

            for (int i = 0; i < WINDOW; i++)
            {
                _real[i] = _window[i] * _hann[i];
                _imag[i] = 0;
            }
            Fft(_real, _imag);
            for (int i = 0; i < _power.Length; i++)
                _power[i] = _real[i] * _real[i] + _imag[i] * _imag[i];
            _spectrumValid = true;
        }

        /// <summary>In-place radix-2 FFT.</summary>
        private static void Fft(float[] real, float[] imag)
        {
            int n = real.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1)
                    j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    (real[i], real[j]) = (real[j], real[i]);
                    (imag[i], imag[j]) = (imag[j], imag[i]);
                }
            }

            for (int length = 2; length <= n; length <<= 1)
            {
                double angle = -2 * Math.PI / length;
                float wr = (float) Math.Cos(angle), wi = (float) Math.Sin(angle);
                for (int i = 0; i < n; i += length)
                {
                    float cr = 1, ci = 0;
                    for (int k = 0; k < length / 2; k++)
                    {
                        int a = i + k, b = i + k + length / 2;
                        float tr = real[b] * cr - imag[b] * ci;
                        float ti = real[b] * ci + imag[b] * cr;
                        real[b] = real[a] - tr;
                        imag[b] = imag[a] - ti;
                        real[a] += tr;
                        imag[a] += ti;
                        float next = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = next;
                    }
                }
            }
        }
    }
}
