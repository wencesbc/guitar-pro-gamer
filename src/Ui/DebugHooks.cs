using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace GuitarProGamer
{
    /// <summary>Command-line helpers for automated checks (after "--"): --shot=file.png --frames=N --screen=menu|lib|game --song=path
    /// --mode=0|1|2 --dlg=amp|tuner|trainer|settings|options|pause|conv|manager|search|audio --measure=N --sim --lang=en|es</summary>
    public class DebugHooks
    {
        readonly Main app;
        string _shot = ""; int _frames = 40; string _dlg = ""; bool _sim; int _measure = -1; bool _auto; int _event = -1; bool _result, _simAudio, _wait; string _simSong = "res://songs/01_ode_to_joy.gp5"; double _waitSince = -1; int _waitIdx = -1;
        // simulated student with synthetic audio (port of tests/sim_game.gd)
        readonly List<(double[] f, int n0)> _tones = new(); readonly HashSet<int> _played = new(); double _last; bool _simStarted; int _finishedAt = -1; readonly HashSet<int> _printed = new();
        static readonly Dictionary<int, (double dt, int semis, double cents)?> Plan = new() { [10] = (-0.090, 0, 0.0), [11] = (0.150, 0, 0.0), [12] = (0.0, 2, 0.0), [13] = null, [14] = (0.0, 0, -35.0) }; double _back = 300;
        bool timingTest, latencyChanged, coreAudioTest, freeTest;
        readonly double[] timingPlan = { 0, -.14, .15, .45 };
        public bool SimulatingInput => _simAudio;
        public string StartScreen; int _simIdx;

        public DebugHooks(Main a)
        {
            app = a;
            foreach (var arg in OS.GetCmdlineUserArgs())
            {
                if (arg == "--audio-check" && OS.GetEnvironment("GPG_TEST") == "1")
                {
                    audioCheck = true;
                    app.Eng.Muted = true;
                    StartScreen = "menu";
                }
                else if (arg == "--practice-test" && OS.GetEnvironment("GPG_TEST") == "1") { practiceTest = true; StartScreen = "game"; }
                else if (arg == "--converter-test" && OS.GetEnvironment("GPG_TEST") == "1") { converterTest = true; StartScreen = "menu"; }
                else if (arg == "--library-test" && OS.GetEnvironment("GPG_TEST") == "1") { libraryTest = true; StartScreen = "menu"; }
                else if (arg == "--free-test" && OS.GetEnvironment("GPG_TEST") == "1") { _simAudio = freeTest = true; StartScreen = "free"; }
                else if (arg == "--coreaudio-test" && OS.GetEnvironment("GPG_TEST") == "1") coreAudioTest = true;
                else if (arg.StartsWith("--shot=")) _shot = arg[7..];
                else if (arg.StartsWith("--frames=")) _frames = int.Parse(arg[9..]);
                else if (arg.StartsWith("--screen=")) StartScreen = arg[9..];
                else if (arg.StartsWith("--song=")) app.Songs.LoadSongFile(arg[7..]);
                else if (arg.StartsWith("--mode=")) { Cfg.Set("mode", int.Parse(arg[7..]), false); app.Game.SelectMode(int.Parse(arg[7..])); app.Game.ApplyOpts(); }
                else if (arg.StartsWith("--dlg=")) _dlg = arg[6..];
                else if (arg.StartsWith("--measure=")) _measure = int.Parse(arg[10..]);
                else if (arg.StartsWith("--event=")) _event = int.Parse(arg[8..]);
                else if (arg.StartsWith("--back=")) _back = double.Parse(arg[7..]);
                else if (arg == "--result") _result = true;
                else if (arg.StartsWith("--simsong=")) _simSong = arg[10..];
                else if (arg == "--simaudio") _simAudio = true;
                else if (arg == "--repeat-test" && OS.GetEnvironment("GPG_TEST") == "1")
                {
                    _simAudio = repeatTest = true;
                    StartScreen = "game";
                }
                else if (arg == "--timing-test" && OS.GetEnvironment("GPG_TEST") == "1")
                {
                    timingTest = _simAudio = _wait = true;
                    StartScreen = "game";
                    _simSong = "res://songs/00_open_strings.gp5";
                }
                else if (arg == "--simwait") { _simAudio = true; _wait = true; }
                else if (arg == "--sim") _sim = true;
                else if (arg == "--autoplay") _auto = true;
            }
            if (_shot != "" || _sim) StartScreen ??= "game";
        }

        bool repeatTest;
        int repeatMode, sentFrames;
        double repeatStart, previousFrameTime, previousVisualTick, peakVisualRate;

        // Three identical targets 300 ms apart. The first pluck rings through
        // target two, with a brief dip, then the string is picked again at 600 ms.
        void RepeatTest(int frame)
        {
            if (frame < 5) return;
            var p = app.Player;
            double now = SongPlayer.NowS();
            if (repeatStart == 0)
            {
                app.Eng.SetProcess(false);
                app.Eng.Running = true;
                Cfg.Set("latency_ms", 0.0, false);
                p.Pause();
                app.Game.SelectMode(++repeatMode);
                app.Song = SongEdit.NewSong("Repeated attack", 100, 2);
                app.Shown = app.Song.Tracks[0];
                for (int i = 0; i < 3; i++)
                    app.Shown.Events.Add(new SEvent { Tick = SongModel.TPQ + i * 480, Dur = 480,
                        Measure = 1, Notes = new() { new SNote(5, 0, 45) } });
                p.SetSong(app.Song); p.SetTrack(app.Shown);
                p.Metronome = p.GuideOn = false;
                p.Speed = 1;
                app.Judge.ResetRun();
                if (repeatMode == 2)
                {
                    // A 100 ms delay leaves the first target open at 250 ms, even
                    // though the uncompensated 200 ms window has already closed.
                    Cfg.Set("latency_ms", 100.0, false);
                    p.HasSync = true;
                    p.SyncTps = 1600;
                    p.SyncTime = SongPlayer.NowS();
                    p.SyncPos = p.Pos + (.25 + app.Eng.OutputLatency()) * p.SyncTps;
                    app.Judge.CheckChallenge();
                    if (app.Sess.Results.ContainsKey(0)) throw new InvalidOperationException("Premature compensated miss");
                    p.SyncPos += .10 * p.SyncTps;
                    app.Judge.CheckChallenge();
                    if (app.Sess.Results.GetValueOrDefault(0)?.Grade != "miss") throw new InvalidOperationException("Missing compensated miss");
                    GD.Print("[repeat] OK compensated challenge deadline");
                    Cfg.Set("latency_ms", 0.0, false);
                    app.Judge.ResetRun();
                }
                p.Play(false);
                repeatStart = previousFrameTime = now;
                previousVisualTick = p.Pos;
                peakVisualRate = 0;
                sentFrames = 0;
                return;
            }
            double rate = app.Eng.MixRate();
            double elapsed = now - repeatStart;
            var frames = new Vector2[(int)(elapsed * rate) - sentFrames];
            for (int i = 0; i < frames.Length; i++)
            {
                double t = sentFrames++ / rate;
                double age = t >= .6 ? t - .6 : t;
                double envelope = .12 * Math.Exp(-age * 2.4);
                if (t > .265 && t < .290) envelope *= .22;
                float sample = (float)(envelope * Math.Sin(2 * Math.PI * 110 * age));
                frames[i] = new Vector2(sample, sample);
            }
            app.Eng.PushInput(frames);
            if (repeatMode == 1)
            {
                double visual = p.VisualPos(0);
                if (p.Waiting && visual > p.CurrentEvent().Tick)
                    throw new InvalidOperationException("The fretboard ran past the pending note");
                // Allow 2 ms for the time between the player update and this hook.
                double step = (now - previousFrameTime + .002) * p.SyncTps;
                if (visual < previousVisualTick || visual - previousVisualTick > 1.4 * step)
                    throw new InvalidOperationException($"Jump on release: {previousVisualTick} to {visual} (step {step})");
                peakVisualRate = Math.Max(peakVisualRate, (visual - previousVisualTick) / step);
                previousFrameTime = now;
                previousVisualTick = visual;
            }
            if (p.Holding && p.Pos != p.CurrentEvent().Tick)
                throw new InvalidOperationException("A hold consumed part of the pending note");
            if (elapsed < .55) return;
            if (elapsed < .60 && (app.Sess.Completed != 1 || repeatMode == 1 && (!p.Holding || p.Ei != 1)))
                throw new InvalidOperationException("Ringing string advanced past a repeated target");
            if (elapsed < .90) return;
            var results = app.Sess.Results;
            bool ok = app.Sess.Completed == 2 && results.ContainsKey(0) &&
                (repeatMode == 1 ? results.ContainsKey(1) && !results.ContainsKey(2)
                                 : results.GetValueOrDefault(1)?.Grade == "miss" && results.ContainsKey(2));
            if (!ok) throw new InvalidOperationException($"Unexpected repeated-note scores in mode {repeatMode}");
            GD.Print($"[repeat] OK mode {repeatMode}, two attacks, scores " +
                string.Join(", ", results.Select(r => $"{r.Key}={r.Value.Grade}")));
            if (repeatMode == 2) app.GetTree().Quit();
            else
            {
                GD.Print($"[repeat] smooth motion, peak normalized step {peakVisualRate:0.00}");
                repeatStart = 0;
            }
        }

        int freeStep;

        // Check the readout and the marker through the real input and analysis path.
        void FreeTest(int frame)
        {
            if (frame < 5) return;
            double now = SongPlayer.NowS();
            if (frame == 5) { app.Eng.SetProcess(false); app.Eng.Running = true; _last = now; return; }
            int midi = freeStep switch { 0 => 55, 1 => 88, _ => 38 };
            double rate = app.Eng.MixRate(), hz = Chords.MidiFreq(midi);
            var fr = new Vector2[Math.Min((int)((now - _last) * rate), (int)rate)];
            _last = now;
            for (int i = 0; i < fr.Length; i++, sentFrames++)
                fr[i] = Vector2.One * (float)(0.2 * Math.Sin(2 * Math.PI * hz * sentFrames / rate));
            app.Eng.PushInput(fr);
            if (_shot != "") return;
            var live = app.Live.State;
            if (frame > 600)
                throw new InvalidOperationException($"Expected {Chords.MidiName(midi)} with marker, heard '{app.FreePlay.NoteText}'");
            if (app.FreePlay.NoteText != Chords.MidiName(midi) || live.Markers.Count != 1) return;
            var marker = live.Markers[0];
            if (app.FreePlay.Track.Tuning[marker.String - 1] + marker.Fret != midi) return;
            GD.Print($"[free] {app.FreePlay.NoteText} on string {marker.String}, fret {marker.Fret}");
            if (++freeStep == 2)
            {
                var dropD = Chords.TuningLabel(new[] { 38, 45, 50, 55, 59, 64 });
                app.Dialogs.Settings.Open();
                var tuning = app.Dialogs.Settings.FindChildren("*", "OptionButton", true, false).OfType<OptionButton>()
                    .Single(b => Enumerable.Range(0, b.ItemCount).Any(i => b.GetItemText(i) == dropD));
                int index = Enumerable.Range(0, tuning.ItemCount).Single(i => tuning.GetItemText(i) == dropD);
                tuning.Select(index);
                tuning.EmitSignal(OptionButton.SignalName.ItemSelected, index);
                app.Dialogs.Settings.Close();
                app.FreePlay.FindChildren("*", "Button", true, false).OfType<Button>()
                    .Single(b => b.TooltipText == I18n.T("Tuner")).EmitSignal(Button.SignalName.Pressed);
                var tuner = app.Dialogs.Tuner.FindChildren("*", "OptionButton", true, false).OfType<OptionButton>().Single();
                if (!app.Dialogs.Tuner.Visible || tuner.GetItemText(tuner.Selected) != dropD)
                    throw new InvalidOperationException("Free play tuner did not open in Drop D");
                app.Dialogs.Tuner.Close();
            }
            else if (freeStep == 3)
            {
                GD.Print("[free] OK G3, high E6 and open D2 after changing tuning without leaving free play");
                app.GetTree().Quit();
            }
        }

        void SimAudio(int frame)
        {
            var pl = app.Player;
            if (frame == 5)
            {
                Cfg.Set("latency_ms", 0.0, false); Cfg.Set("metronome", false, false); Cfg.Set("guide", false, false);
                app.Game.Check("metronome").ButtonPressed = false; app.Game.Check("guide").ButtonPressed = false;
                app.Songs.LoadSongFile(_simSong);
                app.Game.SelectMode(_wait ? 1 : 2); app.Game.ApplyOpts();
                app.Eng.SetProcess(false); app.Eng.Running = true;
                app.Judge.ResetRun(); pl.SeekMeasure(1); pl.Play(false);
                _simStarted = true; _last = SongPlayer.NowS();
                return;
            }
            if (!_simStarted) return;
            double now = SongPlayer.NowS();
            int n = (int)((now - _last) * 48000.0); _last = now;
            var tr = pl.Track;
            if (timingTest)
            {
                int count = app.Sess.Completed;
                // Change compensation after the first attack, before its pitch result.
                // The measured offset must still use the latency at attack time.
                if (!latencyChanged && count == 0 && _tones.Count > 0 && _tones[0].n0 >= 2400)
                {
                    Cfg.Set("latency_ms", 120.0, false);
                    latencyChanged = true;
                }
                if (count == 1 && Cfg.GetD("latency_ms") != 0) Cfg.Set("latency_ms", 0.0, false);
                if ((pl.Holding && count < 3) || frame > 2000)
                {
                    GD.PushError($"Unexpected hold or timeout at target {count}");
                    app.GetTree().Quit(1);
                    return;
                }
                if (count == timingPlan.Length)
                {
                    var offsets = app.Sess.Results.OrderBy(pair => pair.Key).Select(pair => pair.Value.Dt).ToArray();
                    bool ok = latencyChanged && offsets.Zip(timingPlan).All(pair => pair.First.HasValue && Math.Abs(pair.First.Value - pair.Second * 1000) < 60);
                    GD.Print($"[timing] {(ok ? "OK" : "FAIL")} offsets (ms): {string.Join(", ", offsets)}");
                    app.GetTree().Quit(ok ? 0 : 1);
                    return;
                }
                var target = pl.CurrentEvent();
                if (target != null && pl.HasSync && target.Playable().Count > 0 &&
                    (pl.Waiting ? now - pl.ArmedTime : (pl.Pos - target.Tick) / pl.SyncTps) >= timingPlan[count] &&
                    _played.Add(pl.Ei))
                {
                    if (count == 3 && !pl.Holding) { GD.PushError("Missing target did not pause playback"); app.GetTree().Quit(1); return; }
                    _tones.Add((target.Playable().Select(nt => Chords.MidiFreq(nt.Midi)).ToArray(), 0));
                }
            }
            else if (_wait)
            {
                // Learn mode: when the song waits for a note, the student plays it ~0.3 s later
                if (pl.Waiting && pl.Ei != _waitIdx) { _waitIdx = pl.Ei; _waitSince = now; }
                if (pl.Waiting && _waitSince > 0 && now - _waitSince > 0.3 && !_played.Contains(pl.Ei))
                {
                    _played.Add(pl.Ei);
                    var e = pl.Track.Events[pl.Ei];
                    _tones.Add((e.Playable().Select(nt => Chords.MidiFreq(nt.Midi)).ToArray(), 0));
                }
            }
            else if (pl.Playing && pl.HasSync)
            {
                double tps = pl.SyncTps;
                for (int i = 0; i < tr.Events.Count; i++)
                {
                    var e = tr.Events[i];
                    if (_played.Contains(i) || e.Playable().Count == 0) continue;
                    var cfg = Plan.TryGetValue(i, out var c) ? c : (0.012, 0, 0.0);
                    if (cfg == null) { _played.Add(i); continue; }
                    if (pl.Pos >= e.Tick + cfg.Value.dt * tps)
                    {
                        _played.Add(i);
                        _tones.Add((e.Playable().Select(nt => Chords.MidiFreq(nt.Midi + cfg.Value.semis) * Math.Pow(2.0, cfg.Value.cents / 1200.0)).ToArray(), 0));
                    }
                    else if (e.Tick > pl.Pos + 2000.0) break;
                }
            }
            var fr = new Vector2[n];
            for (int i = 0; i < n; i++)
            {
                double s = 0;
                foreach (var t in _tones)
                {
                    double tt = (t.n0 + i) / 48000.0, env = Math.Exp(-tt / 0.25);
                    if (env < 0.01) continue;
                    foreach (var f in t.f) for (int k = 0; k < 4; k++) s += 0.1 * Math.Pow(0.5, k) * Math.Sin(2 * Math.PI * f * (k + 1) * tt) * env;
                }
                fr[i] = new Vector2((float)s, (float)s);
            }
            for (int i = 0; i < _tones.Count; i++) _tones[i] = (_tones[i].f, _tones[i].n0 + n);
            _tones.RemoveAll(t => t.n0 >= 48000);
            app.Eng.PushInput(fr);
            foreach (var kv in app.Sess.Results)
                if (_printed.Add(kv.Key)) GD.Print($"note {kv.Key}: {kv.Value.Grade} dt={kv.Value.Dt:F1} cents={kv.Value.Cents:F1}");
            if (pl.Finished && _finishedAt < 0) _finishedAt = frame;
            if (_finishedAt > 0 && frame > _finishedAt + 3)
            {
                var sm = app.Sess.Summary;
                var e = Cfg.ProgEntry(app.ProgressKey);
                GD.Print($"SUMMARY: {(sm == null ? "none (see result screen)" : $"acc={sm.Acc:F1} stars={sm.Stars} score={sm.Score} combo={sm.MaxCombo}")}");
                GD.Print($"progress: {e?.ToJsonString()}");
                app.GetTree().Quit();
            }
            if (frame > 9000) { GD.Print($"TIMEOUT playing={pl.Playing} pos={pl.Pos} results={app.Sess.Results.Count}"); app.GetTree().Quit(); }
        }

        static void Dump(Node n, int depth)
        {
            if (n is Control c && c.Visible && depth < 7)
                GD.Print($"[dump] {new string(' ', depth * 2)}{c.GetType().Name} {c.Name} pos={c.GlobalPosition} size={c.Size}");
            foreach (var ch in n.GetChildren()) if (ch is Control cc && cc.Visible || ch is not Control) Dump(ch, depth + 1);
        }

        // Exercise the real pause and result buttons without requiring audio hardware.
        bool practiceTest;
        void PracticeTest(int frame)
        {
            var p = app.Player;
            void Require(bool ok, string step)
            {
                if (!ok) throw new InvalidOperationException(step);
                GD.Print($"[practice] OK {step}");
            }
            switch (frame)
            {
                case 5:
                    app.Game.SelectMode(1);
                    app.Game.SetLoop(2, 3);
                    app.Game.Restart();
                    Require(p.Playing && p.HasLoop && p.Pos == p.Loop.a, "start at selected bar");
                    app.Dialogs.OpenPause();
                    Require(!p.Playing, "pause");
                    break;
                case 7:
                    GuitarNav.Navigate(app.Dialogs.Pause, GuitarNav.Move.Enter);
                    Require(p.Playing && !app.Dialogs.Pause.Visible, "resume using guitar command");
                    p.SeekMeasure(3);
                    app.Dialogs.OpenPause();
                    break;
                case 9:
                    GuitarNav.Navigate(app.Dialogs.Pause, GuitarNav.Move.Next);
                    GuitarNav.Navigate(app.Dialogs.Pause, GuitarNav.Move.Next);
                    GuitarNav.Navigate(app.Dialogs.Pause, GuitarNav.Move.Enter);
                    Require(p.Playing && p.Pos == p.Loop.a, "restart honors loop");
                    if (!app.Song.HasAudio)
                    {
                        // Allow the bundled lesson to exercise the audio player without a recording.
                        app.Song.AudioPath = ProjectSettings.GlobalizePath("user://practice-test.wav");
                        using var silence = new AudioStreamWav { MixRate = 8000, Data = new byte[32000] };
                        silence.SaveToWav(app.Song.AudioPath);
                        app.Song.BeatTimes = new[] { 0.0, .5 };
                    }
                    app.Audio.UpdateBacking();
                    Require(app.Audio.Backing.Playing, "learn plays backing between targets");
                    p.Waiting = true;
                    p.ArmedTime = SongPlayer.NowS();
                    p.CheckDeadline(p.ArmedTime + .15, 0, 0);
                    app.Audio.UpdateBacking();
                    Require(app.Audio.Backing.Playing, "backing continues through learn grace period");
                    p.CheckDeadline(p.ArmedTime + .25, 0, 0);
                    app.Audio.UpdateBacking();
                    Require(!app.Audio.Backing.Playing, "waiting silences backing");
                    app.Game.Tick(frame);
                    Require(app.Game.Immersive && !app.Game.PlayBtn.IsVisibleInTree() &&
                        !app.Game.Timeline.IsVisibleInTree() && !app.Game.ChordPanelView.IsVisibleInTree(), "hide controls while awaiting a note");
                    app.Game._Input(new InputEventMouseMotion { Relative = new Vector2(6, 1) });
                    Require(app.Game.Immersive, "mouse motion keeps controls hidden");
                    app._Input(new InputEventKey { Pressed = true, Keycode = Key.Space });
                    app.Game.Tick(frame);
                    Require(!p.Playing && app.Game.PlayBtn.IsVisibleInTree() && app.Game.Timeline.IsVisibleInTree(), "space restores controls");
                    app._Input(new InputEventKey { Pressed = true, Keycode = Key.Pause });
                    app.Game.Tick(frame);
                    Require(p.Playing && p.Waiting && app.Game.Immersive, "pause key resumes the same target");
                    int i = p.Ei;
                    app.Game.Skip();
                    Require(!p.Waiting && app.Sess.Results[i].Grade == "miss", "skip one target");
                    app.Audio.UpdateBacking();
                    Require(app.Audio.Backing.Playing &&
                        Math.Abs(app.Audio.Backing.GetPlaybackPosition() - app.Song.AudioTimeAt(p.Pos)) < .1, "resume backing at target time");
                    app.Game.ClearLoop();
                    app.Game.SelectMode(2);
                    p.Stop();
                    app.Judge.ResetRun();
                    app.Sess.Add(0, "perfect");
                    app.Judge.FinalizePass();
                    Require(app.Result.Visible, "show summary");
                    break;
                case 11:
                    GuitarNav.Navigate(app.Result, GuitarNav.Move.Enter);
                    Require(!app.Result.Visible && p.Playing && p.HasLoop && p.WaitMode, "practice the suggested range");
                    app.GetTree().Quit();
                    break;
            }
        }

        bool libraryTest, converterTest;
        void LibraryTest(int frame)
        {
            void Require(bool ok, string step)
            {
                if (!ok) throw new InvalidOperationException(step);
                GD.Print($"[library] OK {step}");
            }
            switch (frame)
            {
                case 2:
                    app.Dialogs.Tuner.OpenTuner();
                    app.Dialogs.Settings.Open();
                    Require(app.Dialogs.Settings.IsAncestorOf(app.GetViewport().GuiGetFocusOwner()), "keyboard focus inside settings");
                    app.Dialogs.CloseTop();
                    Require(app.Dialogs.Tuner.IsAncestorOf(app.GetViewport().GuiGetFocusOwner()), "return focus to tuner");
                    app.Dialogs.CloseTop();
                    Require(app.Menu.IsAncestorOf(app.GetViewport().GuiGetFocusOwner()), "return focus to menu");
                    break;
                case 4:
                    app.Dialogs.Amp.Open();
                    var faders = app.Dialogs.Amp.FindChildren("*", "VSlider", true, false).OfType<VSlider>().ToArray();
                    Require(faders.Length == AudioEngine.Params.Length, "one fader per amp parameter");
                    var input = faders[0];
                    double original = input.Value;
                    input.Value = 3.5;
                    Require(app.Eng.P_["input"] == 3.5, "adjust amp input");
                    input.Value = original;
                    app.Dialogs.CloseTop();
                    break;
                case 6:
                    app.Menu.GuitarMove(GuitarNav.Move.Enter);
                    Require(app.Screen == "game" && app.Mode == 1 && app.Player.Playing && app.Song.Path.EndsWith("00_open_strings.gp5"), "first lesson");
                    app.ShowScreen("menu");
                    break;
                case 9:
                    app.Menu.GuitarMove(GuitarNav.Move.Enter);
                    Require(app.Screen == "game" && app.Player.Playing, "resume");
                    app.ShowScreen("menu");
                    break;
                case 12:
                    app.Menu.GuitarMove(GuitarNav.Move.Next);
                    app.Menu.GuitarMove(GuitarNav.Move.Enter);
                    Require(app.Screen == "lib", "open library");
                    break;
                case 14:
                    // Rebuild several times before Godot can run deferred scroll callbacks.
                    var tabs = app.Lib.FindChildren("*", "Button", true, false).OfType<Button>().ToList();
                    foreach (string key in new[] { "Recent", "Favorites", "Start here", "All" })
                    {
                        var tab = tabs.First(b => b.Text == I18n.T(key) && b.ButtonGroup != null);
                        tab.ButtonPressed = true;
                        tab.EmitSignal(Button.SignalName.Pressed);
                    }
                    break;
                case 16:
                    TestPreview(Require);
                    break;
            }
        }

        async void TestPreview(Action<bool, string> require)
        {
            async System.Threading.Tasks.Task WaitForSelection(Tree list)
            {
                for (int i = 0; i < 300; i++)
                {
                    if (list.GetSelected() != null) return;
                    await app.ToSignal(app.GetTree(), SceneTree.SignalName.ProcessFrame);
                }
                throw new TimeoutException("Library did not select a song after loading");
            }

            async System.Threading.Tasks.Task WaitForSound(SongPreview preview, string bus)
            {
                for (int i = 0; i < 300; i++)
                {
                    await app.ToSignal(app.GetTree(), SceneTree.SignalName.ProcessFrame);
                    if (!preview.GetChildren().OfType<AudioStreamPlayer>().Any(v => v.Playing && v.GetPlaybackPosition() > .06)) continue;
                    float peak = AudioServer.GetBusPeakVolumeLeftDb(AudioServer.GetBusIndex(bus), 0);
                    if (peak > -65)
                    {
                        GD.Print($"[library] {bus} preview peak {peak:0.0} dB");
                        return;
                    }
                }
                throw new InvalidOperationException("Preview did not play audio");
            }

            try
            {
                var before = (app.Song, app.Player.Track, app.Player.Pos, app.ProgressKey, app.Sess.Score);
                var list = app.Lib.FindChildren("*", "Tree", true, false).OfType<Tree>().First();
                await WaitForSelection(list);
                var first = list.GetSelected();
                require(first != null && GodotObject.IsInstanceValid(first), "rapid tab changes keep a live selection");
                // Loading stats can reorder and rebind the rows while the preview starts.
                string firstSong = first.GetTooltipText(0);
                app.Lib.TogglePreview();
                var preview = app.Lib.Preview;
                await WaitForSound(preview, "Click");
                var highway = preview.FindChildren("*", "Node3D", true, false).OfType<Highway3D>().Single();
                var clock = highway.Player;
                require(clock.Playing && clock.GuideOn && clock != app.Player && highway.Sess != app.Sess, "independent preview with guide notes");
                var pause = preview.FindChildren("*", "Button", true, false).Single(b => b is not MenuButton);
                pause.EmitSignal(Button.SignalName.Pressed);
                require(!clock.Playing && !preview.GetChildren().OfType<AudioStreamPlayer>().Any(v => v.Playing), "pause silences preview");
                var seek = preview.FindChildren("*", "HSlider", true, false).OfType<HSlider>().Single();
                seek.Value = 2;
                require(!clock.Playing && clock.Pos == clock.Track.Measures[1].Start, "seek to bar 2 while paused");
                pause.EmitSignal(Button.SignalName.Pressed);
                require(clock.Playing, "resume preview");
                var bars = preview.FindChildren("*", "MenuButton", true, false).OfType<MenuButton>().Single().GetPopup();
                bars.EmitSignal(PopupMenu.SignalName.IdPressed, 1);
                require(clock.Playing && clock.Pos == clock.Track.Measures[0].Start, "jump to bar from menu while playing");
                // Never launch the desktop file manager in a headless test.
                var actions = app.Lib.FindChildren("*", "MenuButton", true, false).OfType<MenuButton>()
                    .Single(b => b.TooltipText == I18n.T("Song options")).GetPopup();
                var reveal = app.Lib.RevealFile;
                string revealed = "";
                app.Lib.RevealFile = file => { revealed = file; return System.Threading.Tasks.Task.FromResult(Error.Ok); };
                actions.EmitSignal(PopupMenu.SignalName.AboutToPopup);
                app.Lib.GuitarMove(GuitarNav.Move.Next);
                require(list.GetSelected().GetTooltipText(0) != firstSong && app.Lib.Preview == null && !clock.Playing, "change selection stops preview");
                actions.EmitSignal(PopupMenu.SignalName.IdPressed, 1);
                require(revealed == ProjectSettings.GlobalizePath(clock.Song.Path) && System.IO.File.Exists(revealed),
                    "show in folder keeps the original song's absolute filename");
                string original = revealed;
                actions.EmitSignal(PopupMenu.SignalName.AboutToPopup);
                actions.EmitSignal(PopupMenu.SignalName.IdPressed, 1);
                require(revealed != original && System.IO.File.Exists(revealed), "reopening the menu targets the new selection");
                app.Lib.RevealFile = reveal;
                app.Lib.GuitarMove(GuitarNav.Move.Prev);
                require(list.GetSelected().GetTooltipText(0) == firstSong, "previous song");
                app.Lib.TogglePreview();
                app.Dialogs.Tuner.OpenTuner();
                require(app.Lib.Preview == null, "opening tuner cancels pending preview");
                app.Dialogs.Tuner.Close();

                // Use one local synth sample as the backing file, with an empty tab.
                var song = SongEdit.NewSong("Preview test", bars: 2);
                song.AudioPath = ProjectSettings.GlobalizePath("user://preview-test.wav");
                app.Synth.NoteStream(40).SaveToWav(song.AudioPath);
                SongEdit.BuildBeatTimes(song, 0);
                string path = "user://preview-test.rsong";
                require(SongIO.Save(song, path) == "", "save audio fixture");
                var recorded = new SongPreview(app, path, 0);
                app.Lib.AddChild(recorded);
                await WaitForSound(recorded, "Master");
                var audio = recorded.GetChildren().OfType<AudioStreamPlayer>().Single();
                require(audio.Playing && audio.Stream.GetLength() > 0, "backing audio without guide notes");
                recorded.Stop();
                require(!audio.Playing, "stop silences recording");
                recorded.QueueFree();
                // Put the synthetic recording in an isolated library, with one
                // silent row so selecting a recording is a genuine row change.
                string library = ProjectSettings.GlobalizePath("user://listen-test");
                System.IO.Directory.CreateDirectory(library);
                var previousDir = Cfg.GetNode("songs_dir");
                try
                {
                    song.AudioPath = library.PathJoin("tone.wav");
                    app.Synth.NoteStream(40).SaveToWav(song.AudioPath);
                    song.Tracks[0].Events.Add(new SEvent { Tick = 960, Dur = 960, Notes = { new SNote(6, 0, 40) } });
                    SongEdit.BuildBeatTimes(song, .5);
                    SongIO.Save(song, library.PathJoin("recorded.rsong"));
                    song.Title = "No recording";
                    song.AudioPath = "";
                    SongIO.Save(song, library.PathJoin("silent.rsong"));
                    Cfg.Set("songs_dir", library, false);
                    app.Lib.Refresh();
                    TreeItem Row(string name) => list.GetRoot()?.GetChildren().FirstOrDefault(t => t.GetTooltipText(0).EndsWith(name));
                    for (int i = 0; i < 300 && Row("recorded.rsong") == null; i++)
                        await app.ToSignal(app.GetTree(), SceneTree.SignalName.ProcessFrame);
                    require(Row("recorded.rsong") != null && !app.Lib.Listening, "refresh does not autoplay a recording");
                    Row("silent.rsong").Select(0);
                    Row("recorded.rsong").Select(0);
                    var player = app.Lib.GetChildren().OfType<AudioStreamPlayer>().Single();
                    for (int i = 0; i < 300 && !player.Playing; i++)
                        await app.ToSignal(app.GetTree(), SceneTree.SignalName.ProcessFrame);
                    require(player.Playing && app.Lib.Preview == null, "selection plays the recording without opening preview");
                    require(player.GetPlaybackPosition() >= .39, "audition skips the lead-in before the first beat");
                    app.Lib.TogglePreview();
                    require(!player.Playing && app.Lib.Preview != null, "preview takes over without doubling the audio");
                    await WaitForSound(app.Lib.Preview, "Master");
                    Row("silent.rsong").Select(0);
                    Row("recorded.rsong").Select(0);
                    require(app.Lib.Listening, "second recording selected");
                    Row("silent.rsong").Select(0);
                    await app.ToSignal(app.GetTree().CreateTimer(.2), SceneTreeTimer.SignalName.Timeout);
                    require(!app.Lib.Listening && !player.Playing, "a stale load cannot start after changing rows");
                }
                finally
                {
                    Cfg.SetNode("songs_dir", previousDir, false);
                    app.Lib.Refresh();
                }
                app.Dialogs.OpenSearch();
                await WaitForSelection(app.Dialogs.Search.Lib.FindChildren("*", "Tree", true, false).OfType<Tree>().First());
                app.Dialogs.Search.Lib.TogglePreview();
                var searchPreview = app.Dialogs.Search.Lib.Preview;
                await WaitForSound(searchPreview, "Click");
                app.Dialogs.Search.Close();
                require(app.Dialogs.Search.Lib.Preview == null && !searchPreview.GetChildren().OfType<AudioStreamPlayer>().Any(v => v.Playing), "closing search stops preview");
                await app.ToSignal(app.GetTree().CreateTimer(.15), SceneTreeTimer.SignalName.Timeout);
                require(!GodotObject.IsInstanceValid(searchPreview) && !GodotObject.IsInstanceValid(recorded), "release preview players and viewports");
                require(before == (app.Song, app.Player.Track, app.Player.Pos, app.ProgressKey, app.Sess.Score), "preview preserves practice state");
                var search = app.Lib.FindChildren("*", "LineEdit", true, false).OfType<LineEdit>().First(l => l.IsVisibleInTree());
                search.Text = "ode joy";
                search.EmitSignal(LineEdit.SignalName.TextSubmitted, search.Text);
                require(app.Screen == "game" && app.Song.Path.EndsWith("01_ode_to_joy.gp5"), "search and play a bundled song");
                app.GetTree().Quit();
            }
            catch (Exception ex) { GD.PushError(ex.ToString()); app.GetTree().Quit(1); }
        }

        bool audioCheck;
        int _audioPass;
        double _audioStop;

        // A live hardware check. Report levels only, with the amp muted throughout.
        void CheckAudio()
        {
            double now = Time.GetTicksMsec() / 1000.0;
            if (_audioPass == 2)
            {
                if (now >= _audioStop) app.GetTree().Quit();
                return;
            }
            if ((!app.Eng.Running || now - app.Eng.StartedAt < 2.4) && now < 12) return;
            bool ok = app.Eng.Running && !app.Eng.Connecting && !app.Eng.WrongInput && app.Eng.AbsMaxIn > 0;
            GD.Print($"[audio-test] pass={_audioPass+1} ok={ok} samples={app.Eng.FramesIn} peak={app.Eng.AbsMaxIn:F6}");
            if (!ok) { app.GetTree().Quit(1); return; }
            if (++_audioPass == 1) app.Audio.RestartAudio();
            else { app.Audio.StopAudio(); _audioStop = now + .3; }
        }

        public void Tick(int frame)
        {
            if (coreAudioTest)
            {
                try
                {
                    SelfTest.CoreAudioChecks((ok, message) =>
                    {
                        if (!ok) throw new InvalidOperationException(message);
                        GD.Print($"[coreaudio] OK {message}");
                    });
                    GD.Print("[coreaudio] ALL OK");
                    app.GetTree().Quit();
                }
                catch (Exception ex) { GD.PushError(ex.ToString()); app.GetTree().Quit(1); }
                return;
            }
            if (audioCheck) { CheckAudio(); return; }
            if (repeatTest)
            {
                try { RepeatTest(frame); }
                catch (Exception ex) { GD.PushError(ex.ToString()); app.GetTree().Quit(1); }
                return;
            }
            if (converterTest) { if (frame == 3) ConverterTest.Run(app); return; }
            if (libraryTest)
            {
                try { LibraryTest(frame); }
                catch (Exception ex) { GD.PushError(ex.ToString()); app.GetTree().Quit(1); }
                return;
            }
            if (practiceTest)
            {
                try { PracticeTest(frame); }
                catch (Exception ex) { GD.PushError(ex.ToString()); app.GetTree().Quit(1); }
                return;
            }
            if (frame == 4 && StartScreen == "edit") app.Editor.OpenCurrent("menu");
            if (StartScreen == "edit" && OS.GetCmdlineUserArgs().Contains("--editkeys"))
            {
                // types on the tablature like a user would: 3 on the 1st string, a 12 on the next cell, moves it up a string, then undoes nothing
                void K(Key k, bool shift = false) { Input.ParseInputEvent(new InputEventKey { Keycode = k, Pressed = true, ShiftPressed = shift }); Input.ParseInputEvent(new InputEventKey { Keycode = k, Pressed = false }); }
                switch (frame)
                {
                    case 20: K(Key.Key3); break;
                    case 24: K(Key.Right); break;
                    case 28: K(Key.Key1); break;
                    case 30: K(Key.Key2); break;
                    case 34: K(Key.Up, true); break;
                    case 38: K(Key.Right); K(Key.Right); K(Key.Key7); break;
                    case 42: K(Key.X); break;
                    case 50: GD.Print($"[editkeys] events={app.Editor.Tr.Events.Count} dirty={app.Editor.Dirty} cur={app.Editor.CurTick}/{app.Editor.CurString} " + string.Join(" ", app.Editor.Tr.Events.Take(4).Select(e => e.Tick + ":" + string.Join(",", e.Notes.Select(n => $"{n.String}-{n.Fret}{(n.Kind == NoteKind.Dead ? "x" : "")}"))))); break;
                }
            }
            if (_dlg != "" && frame == 5)
            {
                var d = app.Dialogs;
                ModalWindow w = _dlg switch { "amp" => d.Amp, "tuner" => d.Tuner, "trainer" => d.Trainer, "settings" => d.Settings, "options" => d.Options, "pause" => d.Pause, "conv" => d.Conv, "search" => d.Search, "manager" => d.Manager, "audio" => d.AudioSync, _ => null };
                w?.Open();
            }
            if (frame == 9 && OS.GetCmdlineUserArgs().Contains("--preview"))
                (app.Dialogs.Search.Visible ? app.Dialogs.Search.Lib : app.Lib).TogglePreview();
            if (frame == 6 && OS.GetCmdlineUserArgs().Contains("--dump")) Dump(app.UiRoot, 0);
            if (frame == 6 && _measure > 0 && app.Player.Track != null) { app.Player.SeekMeasure(_measure); if (app.Menu.Visible) app.Menu.Refresh(); }
            if (frame == 7 && _event >= 0 && app.Player.Track != null) app.Player.SeekTick(app.Player.Track.Events[_event].Tick - _back);
            if (frame == 9 && _result)
            {
                var rs = new RunSummary { Acc = 93.4, Stars = 3, Score = 14250, MaxCombo = 42, Counts = new() { ["perfect"] = 30, ["good"] = 10, ["ok"] = 3, ["wrong"] = 1, ["miss"] = 2 }, Record = true, LevelUp = 2,
                    Title = "Ode to Joy", Artist = "Beethoven", Track = "Guitar", PrevAcc = 80, XpBefore = 1800, XpAfter = 16050, Lvl = 3, LvlLo = 8000, LvlHi = 18000, Full = true };
                for (int i = 1; i <= 24; i++) rs.Meas.Add((i, i % 7 == 0 ? 55 : i % 5 == 0 ? -1 : i % 3 == 0 ? 78 : 96));
                app.ShowResult(rs);
            }
            if (frame == 8 && _auto && app.Player.Track != null) { app.Player.Play(false); }
            // simulated student: grades the notes as they arrive (to see the effects without a guitar)
            if (_sim && frame == 8 && app.Player.Track != null)
            {
                app.Player.Play(false);
                // Seeking into the demo should also show the streak leading up to that note.
                _simIdx = 0;
            }
            if (_sim && app.Player.Playing && app.Player.Track != null)
            {
                var tr = app.Player.Track; var evs = tr.Events;
                while (_simIdx < evs.Count && evs[_simIdx].Tick < app.Player.Pos)
                {
                    if (evs[_simIdx].Playable().Count > 0)
                    {
                        string g = (_simIdx % 40) switch
                        {
                            32 => "wrong", 38 => "miss", _ => _simIdx % 5 == 2 ? "good" : "perfect"
                        };
                        app.Sess.Add(_simIdx, g, 8.0);
                    }
                    _simIdx++;
                }
                if (frame == 8) app.Sess.Fx.Clear();
            }
            if (freeTest)
            {
                try { FreeTest(frame); }
                catch (Exception ex) { GD.PushError(ex.ToString()); app.GetTree().Quit(1); }
            }
            else if (_simAudio) SimAudio(frame);
            if (_shot != "" && frame == _frames)
            {
                var img = app.GetViewport().GetTexture().GetImage();
                img.SavePng(_shot);
                GD.Print($"[debug] screenshot saved: {_shot} ({img.GetWidth()}x{img.GetHeight()})");
                app.GetTree().Quit();
            }
        }
    }
}
