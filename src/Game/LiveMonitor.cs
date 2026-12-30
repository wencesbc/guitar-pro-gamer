using System;
using System.Collections.Generic;

namespace GuitarProGamer
{
    /// <summary>One live glowing marker placed on the 3D fretboard for what the player is playing right now.</summary>
    public readonly struct LiveMarker
    {
        public readonly int String;      // 1..N (1 = thinnest)
        public readonly int Fret;        // 0..MaxFret
        public readonly int Midi;        // nearest MIDI note
        public readonly double Cents;    // deviation in cents
        public readonly bool OnTarget;   // matches active target pitch/chord note
        public readonly bool HasTarget;  // an active target exists for comparison
        public readonly bool OpenSolo;   // true = wide open-string bar; false = chord-pill open marker

        public LiveMarker(int s, int fret, int midi, double cents, bool onTarget, bool hasTarget, bool openSolo)
        {
            String = s; Fret = fret; Midi = midi; Cents = cents;
            OnTarget = onTarget; HasTarget = hasTarget; OpenSolo = openSolo;
        }
    }

    /// <summary>Shared real-time playing snapshot read by Highway3D and HudOverlay each frame.</summary>
    public sealed class LiveState
    {
        public bool Active;
        public float Alpha;
        public double Hz;
        public int Midi;
        public double Cents;
        public bool IsChord;
        public string ChordName = "";
        public int ChordMatched;
        public int ChordTotal;
        public int TargetString;         // >0 when a single-note target is active
        public int TargetFret;
        public double TargetBend;
        public bool OnTarget;
        public readonly List<LiveMarker> Markers = new(6);

        public void Reset()
        {
            Active = false;
            Alpha = 0f;
            Hz = 0;
            Midi = 0;
            Cents = 0;
            IsChord = false;
            ChordName = "";
            ChordMatched = 0;
            ChordTotal = 0;
            TargetString = 0;
            TargetFret = 0;
            TargetBend = 0;
            OnTarget = false;
            Markers.Clear();
        }
    }

    /// <summary>Tracks what the guitarist is playing in real time (single notes and chord strings)
    /// and anchors it onto the 3D fretboard and HUD pill without blocking audio or rendering.</summary>
    public sealed class LiveMonitor
    {
        public const int MaxFret = 24;
        const double PollInterval = 0.055;       // ~18 Hz background analysis
        const double HoldSeconds = 0.18;         // keep visible briefly between plucks
        const double FadeSeconds = 0.24;         // smooth fade-out when silent
        const double InTuneCents = 35.0;

        readonly Main app;
        public readonly LiveState State = new();

        double _nextPoll, _lastSubmit, _lastHeardTime = -10.0;
        double _lastRms;
        bool _pending;
        int _prevString, _prevFret;
        int _lastMidi = -1, _pendingOctaveMidi = -1, _pendingOctaveHits;
        List<double> _jobFreqs = new(6);
        readonly List<SNote> _targetNotes = new(6);
        string _targetChordName = "";

        public LiveMonitor(Main a) { app = a; }

        public void Clear()
        {
            if (_pending) app.Ana?.Take("live");
            _pending = false;
            _lastHeardTime = -10.0;
            _lastRms = 0;
            _lastMidi = -1;
            _pendingOctaveMidi = -1;
            _pendingOctaveHits = 0;
            _prevString = 0;
            _prevFret = 0;
            State.Reset();
        }

        // ---------------------------------------------------------------- pure pitch & fretboard mapping

        /// <summary>Converts Hz to nearest integer MIDI note and cents offset in [-50, +50].
        /// When centOffset != 0 (detuned recording), accepts whichever reference (A440 or song) is closer.</summary>
        public static (int midi, double cents) FreqToMidi(double hz, double centOffset = 0)
        {
            if (hz <= 0) return (0, 0);
            double raw = 69.0 + 12.0 * Math.Log2(hz / 440.0);
            int mStd = (int)Math.Round(raw);
            double cStd = (raw - mStd) * 100.0;
            if (Math.Abs(centOffset) < 1e-3) return (mStd, cStd);
            double rawDet = raw - centOffset / 100.0;
            int mDet = (int)Math.Round(rawDet);
            double cDet = (rawDet - mDet) * 100.0;
            return Math.Abs(cDet) < Math.Abs(cStd) ? (mDet, cDet) : (mStd, cStd);
        }

        /// <summary>Returns smooth opacity (0..1) given elapsed seconds since last detected signal.</summary>
        public static float ComputeFadeAlpha(double silenceAge)
        {
            if (silenceAge <= HoldSeconds) return 1f;
            double fade = 1.0 - (silenceAge - HoldSeconds) / FadeSeconds;
            return (float)Math.Clamp(fade, 0.0, 1.0);
        }

        /// <summary>Maps a detected MIDI note to the most likely (string, fret) on the guitar neck,
        /// anchoring tightly to the active target (including off-by-few-frets and adjacent-string mistakes)
        /// or to the visible camera region + previous string in free play.</summary>
        public static bool TryResolvePosition(
            int midi,
            IReadOnlyList<int> tuning,
            IReadOnlyList<SNote> targetNotes,
            double camCenter,
            double camSpan,
            int prevString,
            int prevFret,
            out int bestString,
            out int bestFret,
            out bool onTarget)
        {
            bestString = 0;
            bestFret = 0;
            onTarget = false;
            if (tuning == null || tuning.Count == 0) return false;

            // Special cases for a single-note target with bend or natural harmonic:
            // keep the marker anchored on the fretted position instead of jumping up the neck.
            if (targetNotes != null && targetNotes.Count == 1)
            {
                var tn = targetNotes[0];
                if (tn.String >= 1 && tn.String <= tuning.Count)
                {
                    if (tn.Bend > 0 && midi >= tn.Target && midi <= tn.Target + (int)Math.Ceiling(tn.Bend))
                    {
                        bestString = tn.String;
                        bestFret = tn.Fret;
                        onTarget = false; // caller decides exact bend match from continuous cents
                        return true;
                    }
                    if (tn.Shift != 0 && midi == tn.Target)
                    {
                        bestString = tn.String;
                        bestFret = tn.Fret;
                        onTarget = true;
                        return true;
                    }
                }
            }

            double bestCost = double.MaxValue;
            bool hasTargets = targetNotes != null && targetNotes.Count > 0;
            double halfWin = camSpan * 0.5 + 2.0;

            for (int s = 1; s <= tuning.Count; s++)
            {
                int f = midi - tuning[s - 1];
                if (f < 0 || f > MaxFret) continue;

                double cost;
                bool exact = false;

                if (hasTargets)
                {
                    double minDist = double.MaxValue;
                    for (int ti = 0; ti < targetNotes.Count; ti++)
                    {
                        var tn = targetNotes[ti];
                        if (s == tn.String && f == tn.Fret)
                        {
                            minDist = -10.0;
                            exact = true;
                            break;
                        }
                        double d = (tn.Fret == 0 && f == 0)
                            ? 0.8 * Math.Abs(s - tn.String)
                            : Math.Abs(f - tn.Fret) + 1.6 * Math.Abs(s - tn.String);
                        if (d < minDist) minDist = d;
                    }
                    cost = minDist;
                    if (!exact)
                    {
                        if (f > 0 && Math.Abs(f - camCenter) > halfWin) cost += 2.5;
                        if (s == prevString && Math.Abs(f - prevFret) <= 4) cost -= 0.15;
                        cost += 0.02 * f;
                    }
                }
                else
                {
                    double distCam = f == 0 ? Math.Min(Math.Abs(camCenter), 3.5) : Math.Abs(f - camCenter);
                    cost = distCam + 0.05 * f;
                    if (f > 0 && Math.Abs(f - camCenter) > halfWin) cost += 2.5;
                    if (prevString > 0 && s == prevString && Math.Abs(f - prevFret) <= 5) cost -= 0.8;
                }

                if (cost < bestCost)
                {
                    bestCost = cost;
                    bestString = s;
                    bestFret = f;
                    onTarget = exact;
                }
            }

            return bestString > 0;
        }

        /// <summary>True when a chord target has >= 2 detected notes that are NOT just harmonics of a single YIN pitch.</summary>
        public static bool IsPolyphonicChord(double yinHz, IReadOnlyList<double> targetFreqs, bool[] heard, out int heardCount)
        {
            heardCount = 0;
            if (heard == null || targetFreqs == null || heard.Length != targetFreqs.Count) return false;
            int nonHarmonic = 0;
            for (int i = 0; i < heard.Length; i++)
            {
                if (!heard[i]) continue;
                heardCount++;
                if (yinHz <= 0) continue;
                double f = targetFreqs[i];
                bool isHarm = false;
                for (int h = 1; h <= 4; h++)
                {
                    if (Math.Abs(f / (yinHz * h) - 1.0) < 0.045) { isHarm = true; break; }
                }
                if (!isHarm) nonHarmonic++;
            }
            if (heardCount < 2) return false;
            return yinHz <= 0 || nonHarmonic >= 1;
        }

        // ---------------------------------------------------------------- per-frame live tracking

        static bool HasPlayable(SEvent ev)
        {
            for (int i = 0; i < ev.Notes.Count; i++)
                if (ev.Notes[i].Playable) return true;
            return false;
        }

        SEvent FindActiveTarget(STrack tr)
        {
            if (tr == null || tr.Events.Count == 0) return null;
            var p = app.Player;
            if (p.Waiting && p.CurrentEvent() is SEvent wev && HasPlayable(wev)) return wev;
            if (!p.Playing)
            {
                int idx = p.BisectEvents(p.Pos - 1);
                while (idx < tr.Events.Count && !HasPlayable(tr.Events[idx])) idx++;
                if (idx >= tr.Events.Count || (p.HasLoop && tr.Events[idx].Tick >= p.Loop.b)) return null;
                return tr.Events[idx];
            }
            double pos = p.VisualPos(app.Eng.OutputLatency());
            double tps = p.HasSync && p.SyncTps > 0
                ? p.SyncTps
                : (app.Song?.BpmAt(Math.Max(pos, 0)) ?? 120.0) / 60.0 * SongModel.TPQ * p.Speed;
            double back = 0.35 * tps, ahead = 0.75 * tps;
            int i = p.BisectEvents(pos - back);
            if (i > 0)
            {
                var prev = tr.Events[i - 1];
                if ((!p.HasLoop || prev.Tick >= p.Loop.a) && prev.Tick + prev.Dur >= pos && HasPlayable(prev))
                    i--;
            }
            SEvent best = null;
            double bestDist = double.MaxValue;
            for (; i < tr.Events.Count; i++)
            {
                var ev = tr.Events[i];
                if (ev.Tick > pos + ahead || (p.HasLoop && ev.Tick >= p.Loop.b)) break;
                if (p.HasLoop && ev.Tick < p.Loop.a) continue;
                if (!HasPlayable(ev)) continue;
                double d = (pos >= ev.Tick && pos <= ev.Tick + Math.Max(ev.Dur, (int)(0.18 * tps)))
                    ? 0.0
                    : Math.Abs(ev.Tick - pos);
                if (d < bestDist) { bestDist = d; best = ev; }
            }
            return best;
        }

        void RefreshTargetList(SEvent ev)
        {
            _targetNotes.Clear();
            _targetChordName = "";
            if (ev == null) return;
            for (int i = 0; i < ev.Notes.Count; i++)
                if (ev.Notes[i].Playable) _targetNotes.Add(ev.Notes[i]);
            _targetChordName = ev.Chord ?? "";
        }

        double _detune;

        /// <summary>freeTrack: free play, so there is no target and no recording tuning to follow.</summary>
        public void Update(double now, STrack freeTrack = null)
        {
            var tr = freeTrack ?? app.Player?.Track;
            _detune = freeTrack == null ? app.Song?.CentOffset ?? 0.0 : 0.0;
            if (tr == null || tr.Tuning == null || tr.Tuning.Count == 0) { Clear(); return; }

            if (_pending)
            {
                var res = app.Ana.Take("live");
                if (res != null)
                {
                    _pending = false;
                    ApplyResult(res, tr, now);
                }
                else if (now - _lastSubmit > 0.5)
                {
                    // Safety net if Analyzer was restarted; allocate a fresh list so we never race.
                    _pending = false;
                    _jobFreqs = new List<double>(6);
                }
            }

            if (!_pending && now >= _nextPoll)
            {
                _nextPoll = now + PollInterval;
                var target = freeTrack == null ? FindActiveTarget(tr) : null;
                RefreshTargetList(target);
                _jobFreqs.Clear();
                if (_targetNotes.Count >= 2)
                {
                    for (int i = 0; i < _targetNotes.Count; i++)
                    {
                        var tn = _targetNotes[i];
                        _jobFreqs.Add(Chords.MidiFreq(tn.Target) * Math.Pow(2.0, tn.Bend / 12.0));
                    }
                }
                int baseWin = _jobFreqs.Count >= 2 ? 8192 : 4096;
                var (buf, len) = app.Eng.RentSnapshotWindow("in", baseWin);
                double rate = app.Eng.MixRate();
                double gate = Math.Max(app.Judge.Gate(), 0.004);
                app.Ana.Submit(new AnalysisJob
                {
                    Id = "live",
                    Kind = "live",
                    X = buf,
                    Length = len, Pooled = true,
                    YinLength = app.Eng.WindowSize(4096),
                    Fs = rate,
                    Gate = gate,
                    Freqs = _jobFreqs
                });
                _pending = true;
                _lastSubmit = now;
            }

            // Smooth hold + fade out between notes or when muted.
            if (State.Active)
            {
                float alpha = ComputeFadeAlpha(now - _lastHeardTime);
                State.Alpha = alpha;
                if (alpha <= 0.01f)
                {
                    State.Reset();
                    _lastMidi = -1;
                    _pendingOctaveMidi = -1;
                    _pendingOctaveHits = 0;
                }
            }
        }

        void ApplyResult(AnalysisResult res, STrack tr, double now)
        {
            double gate = Math.Max(app.Judge.Gate(), 0.004);
            double rms = res.Rms;
            bool louder = rms > _lastRms * 1.12;
            _lastRms = rms;

            if (res.Quiet || rms < gate * 0.75) return;

            double detune = _detune;

            // 1) Polyphonic chord mode when target is a chord and >= 2 independent notes ring.
            if (_targetNotes.Count >= 2 && IsPolyphonicChord(res.F, _jobFreqs, res.Heard, out int matched))
            {
                _lastHeardTime = now;
                _lastMidi = -1;
                _pendingOctaveMidi = -1;
                _pendingOctaveHits = 0;

                State.Active = true;
                State.Alpha = 1f;
                State.Hz = 0;
                State.Midi = 0;
                State.Cents = 0;
                State.IsChord = true;
                State.ChordName = _targetChordName;
                State.ChordMatched = matched;
                State.ChordTotal = _targetNotes.Count;
                State.TargetString = 0;
                State.TargetFret = 0;
                State.TargetBend = 0;
                State.OnTarget = matched >= _targetNotes.Count;
                State.Markers.Clear();
                for (int i = 0; i < _targetNotes.Count && State.Markers.Count < 6; i++)
                {
                    if (!res.Heard[i]) continue;
                    var tn = _targetNotes[i];
                    State.Markers.Add(new LiveMarker(tn.String, tn.Fret, tn.Target, 0.0, true, true, openSolo: false));
                }
                return;
            }

            // 2) Single-note mode via YIN pitch.
            double hz = res.F;
            if (hz < 50.0 || hz > Dsp.MaxPitchHz) return;

            var (midi, cents) = FreqToMidi(hz, detune);

            // Reject 1-frame octave jumps during a decaying tail (classic harmonic decay artifact).
            if (_lastMidi >= 0 && Math.Abs(midi - _lastMidi) == 12 && !louder && (now - _lastHeardTime) < 0.25)
            {
                if (_pendingOctaveMidi == midi) _pendingOctaveHits++;
                else { _pendingOctaveMidi = midi; _pendingOctaveHits = 1; }
                if (_pendingOctaveHits < 2)
                {
                    _lastHeardTime = now;
                    return;
                }
            }
            _pendingOctaveMidi = -1;
            _pendingOctaveHits = 0;
            _lastMidi = midi;
            _lastHeardTime = now;

            bool singleTarget = _targetNotes.Count == 1;
            bool hasTarget = _targetNotes.Count > 0;
            double camCenter = app.Highway?.CamCenter ?? 4.0;
            double camSpan = app.Highway?.CamSpan ?? 7.0;

            bool resolved = TryResolvePosition(midi, tr.Tuning, _targetNotes, camCenter, camSpan, _prevString, _prevFret,
                out int st, out int fr, out bool onPos);

            bool onTarget = false;
            double displayCents = cents;
            if (singleTarget)
            {
                var tn = _targetNotes[0];
                double cv = GameJudge.CentsVs(hz, Chords.MidiFreq(tn.Target), tn.Bend, detune);
                double tol = tn.Bend > 0 ? BendListen.Tolerance(tn.Bend) : InTuneCents;
                if (Math.Abs(cv) <= tol && (tn.Bend > 0 || midi == tn.Target))
                {
                    onTarget = true;
                    displayCents = cv;
                }
                else if (tn.Bend > 0 && resolved && st == tn.String && fr == tn.Fret)
                {
                    displayCents = cv;
                }
            }
            else if (hasTarget && onPos && Math.Abs(cents) <= InTuneCents)
            {
                onTarget = true;
            }

            State.Active = true;
            State.Alpha = 1f;
            State.Hz = hz;
            State.Midi = midi;
            State.Cents = displayCents;
            State.IsChord = false;
            State.ChordName = "";
            State.ChordMatched = 0;
            State.ChordTotal = 0;
            State.TargetString = singleTarget ? _targetNotes[0].String : 0;
            State.TargetFret = singleTarget ? _targetNotes[0].Fret : 0;
            State.TargetBend = singleTarget ? _targetNotes[0].Bend : 0;
            State.OnTarget = onTarget;
            State.Markers.Clear();

            if (resolved)
            {
                _prevString = st;
                _prevFret = fr;
                bool openSolo = fr == 0 && !(hasTarget && _targetNotes.Count > 1 && onPos);
                State.Markers.Add(new LiveMarker(st, fr, midi, displayCents, onTarget, hasTarget, openSolo));
            }
        }
    }
}
