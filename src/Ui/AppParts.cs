using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace GuitarProGamer
{
    public class OpenSong { public string Path; public SSong Song; public int Track; public double Pos = -1; }

    /// <summary>Audio engine control: start/stop, the dead-input watchdog, warnings and the backing track.</summary>
    public class AudioControl
    {
        readonly Main app;
        public AudioStreamPlayer Backing;
        readonly Dictionary<string, AudioStream> _streams = new();
        public double RestartT; double WatchT; int WatchTries, _startId; public string WarnAudio = "", WarnErr = "";

        public AudioControl(Main a) { app = a; }

        internal static AudioStream LoadStream(string path) => path.GetExtension().ToLowerInvariant() switch
        {
            "ogg" => AudioStreamOggVorbis.LoadFromFile(path),
            "wav" => AudioStreamWav.LoadFromFile(path),
            "mp3" => AudioStreamMP3.LoadFromFile(path),
            _ => null
        };

        AudioStream BackingStream()
        {
            var s = app.Song;
            if (s == null || s.AudioPath == "") return null;
            if (!_streams.TryGetValue(s.AudioPath, out var st))
            {
                _streams[s.AudioPath] = st = LoadStream(s.AudioPath);
            }
            return st;
        }

        /// <summary>The editor plays the audio alone (to find where bar 1 starts): the sync below is paused meanwhile.</summary>
        public bool Solo;
        public void ForgetStream(string path) => _streams.Remove(path);
        public bool PlaySolo()
        {
            var st = BackingStream();
            if (st == null) return false;
            Backing.Stream = st; Backing.PitchScale = 1f; app.Eng.SetBackingSpeed(1.0);
            Solo = true; Backing.Play(0f);
            return true;
        }

        /// <summary>Plays the original audio in sync with the highway (only converted songs with audio).</summary>
        public void UpdateBacking()
        {
            if (Solo) { if (!Backing.Playing) Solo = false; return; }
            var p = app.Player;
            bool has = app.Song != null && app.Song.HasAudio;
            if (app.Game.BackingCol != null && app.Game.BackingCol.Visible != has) app.Game.BackingCol.Visible = has;
            // Learn advances between targets. On release, restart from the exact song tick.
            bool want = has && p.Playing && !p.Holding && p.Pi >= p.Pre.Count && p.Track != null && (Cfg.GetB("backing_on", true) || app.Screen == "edit");
            if (!want) { if (Backing.Playing) Backing.Stop(); return; }
            double t = app.Song.AudioTimeAt(p.Pos);
            var st = BackingStream();
            if (st == null) return;
            if (Backing.Stream != st) Backing.Stream = st;
            if (Math.Abs(Backing.PitchScale - p.Speed) > 1e-4) { Backing.PitchScale = (float)p.Speed; app.Eng.SetBackingSpeed(p.Speed); }
            if (t < 0.0) { if (Backing.Playing) Backing.Stop(); return; }
            if (!Backing.Playing) Backing.Play((float)t);
            else if (Math.Abs(Backing.GetPlaybackPosition() - t) > 0.15) Backing.Seek((float)t);
        }

        public void StartAudio(bool retry = false)
        {
            _startId++;
            if (!retry) WatchTries = 0;
            WatchT = Time.GetTicksMsec() / 1000.0 + 1.5;
            var s = app.Dialogs.Settings;
            string mode = s.SelectedDriverMode;
            string din = s.SelectedInputName;
            string dout = s.IsAsioSelected ? "" : (!s.OutBox.Disabled && s.OutBox.ItemCount > 0 && s.OutBox.Selected >= 0 ? s.OutBox.GetItemText(s.OutBox.Selected) : "");
            string asioCh = s.SelectedAsioChannel;
            string asioOutCh = s.SelectedAsioOutputChannel;
            int prefBuf = s.SelectedBufferSize;
            int prefRate = s.SelectedSampleRate;
            string err = app.Eng.Start(din, dout, mode, asioCh, asioOutCh, prefBuf, prefRate);
            s.RefreshAsioChannels();
            GD.Print($"[audio] mode={mode} input={din} output={dout} ch={asioCh} outCh={asioOutCh} buf={prefBuf} rate={prefRate} result={(err == "" ? "OK" : err)}");
            app.Game.PowerBtn.SetPressedNoSignal(err == "");
            WarnAudio = err == "" ? "" : I18n.F("⚠ %s Check the settings (gear).", err);
            UpdateWarn();
        }

        /// <summary>If after starting, the input is exactly digital silence (0.0), it is dead: it restarts itself, up to 3 times.</summary>
        public async void Watchdog(double now)
        {
            if (WatchT <= 0.0 || !app.Eng.Running) return;
            if (app.Eng.Connecting) { WatchT = now + 1.5; return; }
            if (now < WatchT) return;
            bool dead = app.Eng.UsingDuplex ? app.Eng.FramesIn == 0 : app.Eng.AbsMaxIn == 0.0;
            GD.Print($"[audio] check: samples={app.Eng.FramesIn} peak={app.Eng.AbsMaxIn:F6} -> {(dead ? "DEAD INPUT" : "input alive")} (attempt {WatchTries})");
            if (!dead || WatchTries >= 3)
            {
                if (dead) GD.Print("[audio] still no signal after 3 restarts; is the cable plugged in, or is the device wrong?");
                WatchT = 0.0; return;
            }
            WatchTries++; WatchT = 0.0;
            GD.Print($"[audio] automatic restart #{WatchTries}");
            app.Eng.Stop();
            await ReopenAfterStop(true);
        }

        // Godot releases the previous microphone playback on the audio thread.
        // Opening a replacement in the same frame can leave it without a stream.
        async System.Threading.Tasks.Task ReopenAfterStop(bool retry)
        {
            int attempt = _startId;
            await app.ToSignal(app.GetTree().CreateTimer(0.4), SceneTreeTimer.SignalName.Timeout);
            if (attempt == _startId && GodotObject.IsInstanceValid(app) && app.IsInsideTree()) StartAudio(retry);
        }

        public void StopAudio()
        {
            _startId++; WatchT = 0;
            app.Player.Pause(); app.Eng.Stop();
            app.Game.PowerBtn.SetPressedNoSignal(false);
            WarnAudio = I18n.T("The amp is off. Press the power button to turn it on.");
            UpdateWarn();
        }

        public void RequestRestart() => RestartT = Time.GetTicksMsec() / 1000.0 + 0.3;

        public async void RestartAudio()
        {
            RestartT = 0;
            app.Dialogs.Settings.SaveAudioSettings();
            StopAudio();
            await ReopenAfterStop(false);
        }

        public void UpdateWarn()
        {
            var texts = new List<string>();
            if (WarnErr != "") texts.Add(WarnErr);
            if (WarnAudio != "") texts.Add(WarnAudio);
            var st = app.Dialogs.Tuner.SongTuning();
            var gt = GuitarTuning();
            bool mismatch = st.Count > 0 && !st.SequenceEqual(gt);
            if (mismatch && Cfg.GetB("adapt_tuning", false))
            {
                texts.Add(I18n.F("Adapted to %s", Chords.TuningShort(gt)));
                bool onlyAdapted = WarnErr == "" && WarnAudio == "";
                app.Game.SetWarning(texts, I18n.T("Use original tuning"), () => { Cfg.Set("adapt_tuning", false); app.Songs.OnTrack(); }, good: onlyAdapted);
                return;
            }
            string tun = TuningWarning();
            if (tun != "") texts.Add(tun);
            app.Game.SetWarning(texts,
                tun != "" ? I18n.T("Adapt to my tuning") : "",
                () => { Cfg.Set("adapt_tuning", true); app.Songs.OnTrack(); },
                good: false,
                btn2Text: tun != "" ? I18n.T("Go to the tuner (the song's tuning)") : "",
                btn2Action: () => app.Dialogs.Tuner.OpenTuner(true));
        }

        public List<int> GuitarTuning()
        {
            var g = Cfg.GetIntList("guitar_tuning");
            return g.Count == 6 ? g : new List<int> { 40, 45, 50, 55, 59, 64 };
        }

        public void SetGuitarTuning(IEnumerable<int> lowToHigh)
        {
            Cfg.SetList("guitar_tuning", lowToHigh);
            if (app.FreePlay.Visible) app.FreePlay.RefreshTuning();
            if (app.Song != null && Cfg.GetB("adapt_tuning", false)) app.Songs.OnTrack();
            else UpdateWarn();
            if (app.Lib.Visible) app.Lib.Refresh();
        }

        string TuningWarning()
        {
            var st = app.Dialogs.Tuner.SongTuning();
            if (st.Count == 0 || st.SequenceEqual(GuitarTuning())) return "";
            return I18n.F("This song uses %s tuning, but your guitar is tuned %s.", Chords.TuningLabel(st), Chords.TuningLabel(GuitarTuning()));
        }
    }

    /// <summary>Open songs: loading, switching between them, track selection and saving/restoring the session.</summary>
    public class OpenSongs
    {
        readonly Main app;
        public List<OpenSong> Library = new();
        public int Cur = -1;
        public STrack BaseTrack;

        public OpenSongs(Main a) { app = a; }

        public void OnSongDeleted(string path)
        {
            for (int i = Library.Count - 1; i >= 0; i--)
                if (Library[i].Path == path)
                {
                    if (i == Cur) { Cur = i; CloseCurrentSong(); }
                    else { Library.RemoveAt(i); if (Cur > i) Cur--; }
                }
        }

        public string LoadSongFile(string path, bool activate = true)
        {
            for (int i = 0; i < Library.Count; i++)
                if (Library[i].Path == path) { if (activate) ActivateSong(i); return ""; }
            var (song, err) = SongLoader.Load(path);
            if (song == null)
            {
                app.Audio.WarnErr = $"⚠ {path.GetFile()}: {err}";
                app.Audio.UpdateWarn();
                return err;
            }
            app.Audio.WarnErr = "";
            Library.Add(new OpenSong { Path = path, Song = song });
            if (activate) ActivateSong(Library.Count - 1);
            SaveState();
            return "";
        }

        /// <summary>A song created in the editor: it has no file until it is saved.</summary>
        public void AddNew(SSong song)
        {
            Library.Add(new OpenSong { Path = "", Song = song });
            ActivateSong(Library.Count - 1);
        }

        /// <summary>The editor saved the song (maybe as a new file).</summary>
        public void PathChanged(string oldPath, string newPath)
        {
            if (Cur >= 0 && Cur < Library.Count) Library[Cur].Path = newPath;
            app.TrackCache.Clear();
            app.Audio.ForgetStream(app.Song?.AudioPath ?? "");
            SaveState();
        }

        /// <summary>Throws away the edits in memory: the song is read again from its file (a new unsaved song is closed).</summary>
        public void ReloadCurrent()
        {
            if (Cur < 0 || Cur >= Library.Count) return;
            app.TrackCache.Clear();
            string p = Library[Cur].Path;
            var song = p != "" && Godot.FileAccess.FileExists(p) ? SongLoader.Load(p).song : null;
            if (song == null) { CloseCurrentSong(); return; }
            Library[Cur].Song = song; app.Song = song;
        }

        /// <summary>Back from the editor: the game takes the song as it is now.</summary>
        public void AfterEdit(int track)
        {
            app.TrackCache.Clear();
            if (Cur < 0 || Cur >= Library.Count) return;
            int c = Cur;
            Library[c].Track = track; Library[c].Pos = -1;
            Cur = -1;                      // so the stale selection of the track box is not stored back
            ActivateSong(c);
        }

        void StoreCurrent()
        {
            if (Cur >= 0 && Cur < Library.Count && app.Player.Track != null)
            {
                Library[Cur].Pos = app.Player.Pos;
                Library[Cur].Track = Math.Max(app.Game.TrackBox.Selected, 0);
            }
        }

        public void ActivateSong(int i)
        {
            if (i < 0 || i >= Library.Count) return;
            app.Player.Pause();
            StoreCurrent();
            Cur = i;
            app.Song = Library[i].Song;
            var tb = app.Game.TrackBox;
            tb.Clear();
            for (int k = 0; k < app.Song.Tracks.Count; k++)
            {
                var t = app.Song.Tracks[k];
                tb.AddItem(I18n.F("Track %d: %s  (%d notes)", k + 1, I18n.Data(t.Name), t.Events.Count));
            }
            tb.Select(Math.Clamp(Library[i].Track, 0, app.Song.Tracks.Count - 1));
            app.Player.SetSong(app.Song);
            OnTrack(Library[i].Pos);
            SaveState();
        }

        public void CloseCurrentSong()
        {
            if (Cur < 0) return;
            app.Player.Pause();
            Library.RemoveAt(Cur);
            app.Player.Track = null; app.Song = null; app.Shown = null; BaseTrack = null; Cur = -1;
            if (Library.Count == 0) { app.Game.TrackBox.Clear(); app.Game.MeasSpin.MaxValue = 1; app.Game.Timeline.QueueRedraw(); }
            else ActivateSong(0);
            SaveState();
        }

        /// <summary>restore: position to recover; -2 = keep the current one; -1 = at the start.</summary>
        public void OnTrack(double restore = -2.0)
        {
            if (app.Song == null) return;
            double keep = restore == -2.0 && app.Player.Track != null ? app.Player.Pos : restore;
            int idx = Math.Max(app.Game.TrackBox.Selected, 0);
            BaseTrack = app.Song.Tracks[idx];
            int easy = Cfg.GetI("easy", 0);
            bool adapt = Cfg.GetB("adapt_tuning", false);
            var myTuning = app.Audio.GuitarTuning();
            string tuneKey = adapt ? string.Join(",", myTuning) : "orig";
            string key = $"{app.Song.Path}|{idx}|{easy}|{tuneKey}";
            if (!app.TrackCache.TryGetValue(key, out var shown))
            {
                var tuned = adapt && !BaseTrack.Adapted ? TrackBuilder.AdaptToTuning(BaseTrack, myTuning) : BaseTrack;
                app.TrackCache[key] = shown = TrackBuilder.SimplifyTrack(tuned, easy);
            }
            app.Shown = shown;
            app.Player.SetTrack(app.Shown);
            if (keep >= 0.0) app.Player.SeekTick(keep);
            int n = app.Shown.Measures.Count;
            app.Game.MeasSpin.MaxValue = n;
            string keyForProgress = $"{SongCatalog.KeyFor(app.Song.Path)}#{idx}";
            if (app.ProgressKey != keyForProgress && app.ProgressKey != "")
                Cfg.Set("loop_on", false, false);
            app.ProgressKey = keyForProgress;
            app.Game.Timeline.ProgressKey = app.ProgressKey;
            app.Game.ApplyOpts();
            app.Judge.ResetRun();
            app.Game.UpdateHud();
            app.Dialogs.Tuner.FillTunings();
            app.Audio.UpdateWarn();
            app.Game.Timeline.QueueRedraw();
            app.Game.ChordPanelView.Refresh();
            SaveState();
        }

        /// <summary>A file chosen or dropped by the player: it is copied into the songs folder and opened from there.</summary>
        public void OpenExternal(string path)
        {
            try { path = SongFolder.Import(path); }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { GD.PushWarning($"Import: {e.Message}"); }    // still playable
            LoadSongFile(path);
            if (app.Lib.Visible) app.Lib.Refresh();
        }

        public void OnFilesDropped(string[] files)
        {
            var ps = new List<string>();
            foreach (var f in files)
            {
                string ext = f.GetExtension().ToLowerInvariant();
                if (ext == "psarc" || DirAccess.DirExistsAbsolute(f)) ps.Add(f);
                else if (SongLoader.Supported.Contains(ext)) OpenExternal(f);
            }
            if (ps.Count > 0) { app.Dialogs.Conv.Open(); app.Dialogs.Conv.AddFiles(ps); }
        }

        public void SaveState()
        {
            StoreCurrent();
            var arr = new System.Text.Json.Nodes.JsonArray();
            foreach (var e in Library) arr.Add(new System.Text.Json.Nodes.JsonObject { ["path"] = e.Path, ["track"] = e.Track, ["pos"] = e.Pos });
            Cfg.SetNode("songs", arr, false);
            Cfg.Set("song_index", Cur, false);
            Cfg.SaveSettings();
        }

        public void RestoreLibrary()
        {
            if (Cfg.GetNode("songs") is System.Text.Json.Nodes.JsonArray arr)
                foreach (var n in arr)
                {
                    if (n is not System.Text.Json.Nodes.JsonObject o) continue;
                    string p = o["path"]?.ToString() ?? "";
                    if (!Godot.FileAccess.FileExists(p)) continue;
                    var (song, _) = SongLoader.Load(p);
                    if (song != null) Library.Add(new OpenSong { Path = p, Song = song, Track = Cfg.EI(o, "track"), Pos = o["pos"] != null ? Cfg.Num(o["pos"]) : -1 });
                }
            if (Library.Count == 0)
            {
                string first = SongFolder.Example("01_ode_to_joy.gp5");
                if (Godot.FileAccess.FileExists(first)) LoadSongFile(first);
            }
            else ActivateSong(Math.Clamp(Cfg.GetI("song_index", 0), 0, Library.Count - 1));
        }
    }
}
