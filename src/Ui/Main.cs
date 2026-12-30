using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Godot;

namespace GuitarProGamer
{
    /// <summary>Root node: owns the shared state (engine, player, session, open song) and the screens.</summary>
    public partial class Main : Node
    {
        public static readonly string[] Modes = { "Listen and watch", "Learn: waits for you to play", "Challenge: play in time and score" };

        public AudioEngine Eng; public SynthBank Synth; public SongPlayer Player = new(); public GameSession Sess = new(); public Analyzer Ana = new();
        public SSong Song; public STrack Shown; public Dictionary<string, STrack> TrackCache = new(); public string ProgressKey = "";
        public GameJudge Judge; public LiveMonitor Live; public OpenSongs Songs; public AudioControl Audio; public Dialogs Dialogs;
        public EditorScreen Editor; public Highway3D Highway; public GameScreen Game; public MenuView Menu; public LibraryView Lib; public ResultView Result;
        public FreePlayScreen FreePlay;
        public CanvasLayer UiLayer; public Control UiRoot; public Theme Theme;
        public string Screen = "menu";
        bool _quitting;
        int _frame; double _saveT, _vstSaveT;
        DebugHooks _dbg; GuitarNav _nav; Control _navSurface;

        public int Mode => Game?.SelectedMode ?? 0;
        public double SpeedPct { get => Game.SpeedSlider.Value; set => Game.SpeedSlider.Value = value; }

        public override void _Ready()
        {
            Cfg.LoadAll();
            I18n.Setup();
            Theme = UiSkin.MakeTheme(menus: true);
            Judge = new GameJudge(this); Live = new LiveMonitor(this); Songs = new OpenSongs(this); Audio = new AudioControl(this); Dialogs = new Dialogs(this);
            Game = new GameScreen(this);
            Eng = new AudioEngine(); AddChild(Eng);
            Synth = new SynthBank(); AddChild(Synth);
            Audio.Backing = new AudioStreamPlayer { Bus = "Backing" }; AddChild(Audio.Backing);
            Eng.SetBackingVolume(Cfg.GetD("backing_vol", 0.8));
            Ana.Start();
            Player.Click += Synth.Click;
            Player.Guide += Synth.PlayEvent;
            Player.PassFinished += () => { if (Screen == "game") Judge.FinalizePass(); };
            if (Cfg.GetNode("params") is System.Text.Json.Nodes.JsonObject saved && saved.Count > 0)
                foreach (var kv in saved) Eng.P_[kv.Key] = Cfg.Num(kv.Value);
            else Eng.SetPreset(Cfg.GetS("preset", "Clean"));
            Eng.ApplyParams();

            // ---- 3D world (only visible on the play screen)
            Highway = new Highway3D { Player = Player, Sess = Sess, Engine = Eng, Live = Live.State, Visible = false };
            AddChild(Highway);
            // ---- 2D interface
            UiLayer = new CanvasLayer { Layer = 10 }; AddChild(UiLayer);
            // Separate roots prevent Godot from inheriting menu icons in the performance HUD.
            UiRoot = new Control { Theme = UiSkin.MakeTheme(), MouseFilter = Control.MouseFilterEnum.Ignore }; UiRoot.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            UiLayer.AddChild(UiRoot);
            Menu = new MenuView(this) { Theme = Theme }; Menu.Action += MenuAction; UiRoot.AddChild(Menu);
            Lib = new LibraryView(this) { Theme = Theme, Visible = false };
            Lib.BackPressed += () => ShowScreen("menu");
            Lib.OpenConverter += () => Dialogs.Conv.Open();
            Lib.ManageLibrary += () => Dialogs.Manager.Open();
            Lib.PlaySong += PlayFromLibrary;
            Lib.TunerRequested += t => Dialogs.Tuner.OpenTuner(t);
            Lib.SongDeleted += Songs.OnSongDeleted;
            UiRoot.AddChild(Lib);
            Game.Visible = false; UiRoot.AddChild(Game);
            Game.BuildUi();
            Result = new ResultView { Theme = Theme };
            Result.Retry += () => { Result.Hide(); Player.Stop(); Judge.ResetRun(); if (!Eng.Running) Audio.StartAudio(); Player.Play(true); };
            Result.Review += (a, b) =>
            {
                Result.Hide();
                Game.SelectMode(1);
                Game.SetLoop(a, b);
                Game.Restart();
            };
            Result.ChooseSong += () => ShowScreen("lib");
            Result.GoMenu += () => ShowScreen("menu");
            UiRoot.AddChild(Result);
            Editor = new EditorScreen(this) { Theme = Theme }; UiRoot.AddChild(Editor);
            Lib.EditSong += p => { if (Songs.LoadSongFile(p) == "") Editor.OpenCurrent("lib"); };
            Lib.NewSong += () => { Songs.AddNew(SongEdit.NewSong(I18n.T("New song"))); Editor.OpenCurrent("lib"); };
            FreePlay = new FreePlayScreen(this) { Theme = UiRoot.Theme, Visible = false }; UiRoot.AddChild(FreePlay);
            Dialogs.Build(UiRoot);
            Dialogs.Conv.OpenSong += p => { Songs.LoadSongFile(p); Dialogs.Conv.Close(); ShowScreen("game"); };
            Dialogs.Conv.LibraryChanged += () => { if (Lib.Visible) Lib.Refresh(); };
            GetWindow().FilesDropped += Songs.OnFilesDropped;
            GetWindow().MinSize = new Vector2I(960, 640);
            SettingsDialog.ApplyFps();
            // automated runs (screenshots, tests) keep the window; the game itself starts in fullscreen
            bool auto = OS.GetEnvironment("GPG_TEST") != "" || OS.GetCmdlineUserArgs().Any(a => a.StartsWith("--shot=") || a.StartsWith("--sim"));
            _keepWindowMode = !auto;
            if (!auto) ApplyFullscreen(Cfg.GetB("fullscreen", true));
            SongFolder.InstallExamples();
            Songs.RestoreLibrary();
            Game.ApplyOpts(); Game.UpdateHud();
            Audio.WarnAudio = I18n.T("Starting audio…"); Audio.UpdateWarn();
            Game.PowerBtn.SetPressedNoSignal(false);
            _nav = new GuitarNav(this);
            _nav.Moved += m =>
            {
                if (_navSurface == Menu) Menu.GuitarMove(m);
                else if (_navSurface == Lib) Lib.GuitarMove(m);
                else if (_navSurface != null) GuitarNav.Navigate(_navSurface, m);
            };
            _dbg = new DebugHooks(this);
            ShowScreen(_dbg.StartScreen ?? "menu");
            Audio.StartAudio();
            GetTree().AutoAcceptQuit = false;
            if (VstRack.IsSupported && OS.GetEnvironment("GPG_TEST") == "")
            {
                Eng.BypassBaseAmp = Cfg.GetB("vst_bypass_amp", false);
                var savedVst = VstRack.FromJson(Cfg.GetNode("vst_rack"));
                if (savedVst.Count > 0) _ = Eng.Vst.LoadConfigsAsync(savedVst);
            }
        }

        public bool IsFullscreen => DisplayServer.WindowGetMode() is DisplayServer.WindowMode.Fullscreen or DisplayServer.WindowMode.ExclusiveFullscreen;
        void ApplyFullscreen(bool on) => DisplayServer.WindowSetMode(on ? DisplayServer.WindowMode.Fullscreen : DisplayServer.WindowMode.Windowed);
        public void SetFullscreen(bool on) { Cfg.Set("fullscreen", on); ApplyFullscreen(on); FullscreenChanged?.Invoke(on); }
        public event Action<bool> FullscreenChanged;
        bool _keepWindowMode;
        /// <summary>Remembers the window mode as it is on exit, also when it was changed from the desktop and not with F11.</summary>
        void SaveWindowMode() { if (_keepWindowMode && Cfg.GetB("fullscreen", true) != IsFullscreen) Cfg.Set("fullscreen", IsFullscreen); }

        public void ReloadScene() => GetTree().ReloadCurrentScene();

        public override void _ExitTree() { Ana.Stop(); }

        public void ShowScreen(string name)
        {
            if (name != "game" && Player != null) { Player.Pause(); Player.FreeStop(); }
            Screen = name;
            Result?.Hide();
            Game.Visible = name == "game";
            bool free = name == "free";
            Highway.Visible = name == "game" || free;
            // Free play draws the bare fretboard: no song notes and no streak from the last run.
            Highway.Player = free ? null : Player;
            Highway.Sess = free ? null : Sess;
            FreePlay.Visible = free;
            if (free) FreePlay.RefreshTuning();
            Menu.Visible = name == "menu";
            Lib.Visible = name == "lib";
            Editor.Visible = name == "edit";
            if (name != "game") Game.SetImmersive(false);
            if (name == "menu") Menu.Refresh();
            if (name == "game") Game.UpdateHud();
        }

        void MenuAction(string act)
        {
            switch (act)
            {
                case "continue": ShowScreen("game"); Game.TogglePlay(); break;
                case "lesson": PlayFromLibrary(SongFolder.Example("00_open_strings.gp5"), 1); break;
                case "library": ShowScreen("lib"); break;
                case "free": if (!Eng.Running) Audio.StartAudio(); ShowScreen("free"); break;
                case "tuner": Dialogs.Tuner.OpenTuner(); break;
                case "trainer": Dialogs.Trainer.Open(); break;
                case "amp": Dialogs.Amp.Open(); break;
                case "convert": Dialogs.Conv.Open(); break;
                case "opts": Dialogs.Options.Open(); break;
                case "settings": Dialogs.Settings.Open(); break;
                case "quit": RequestQuit(); break;
            }
        }

        public void PlayFromLibrary(string path, int mode, int track = -1)
        {
            if (Songs.LoadSongFile(path) != "") return;
            Game.SelectMode(mode);
            Cfg.Set("mode", mode);
            if (track >= 0 && track < Game.TrackBox.ItemCount && track != Game.TrackBox.Selected) { Game.TrackBox.Select(track); Songs.OnTrack(-1.0); }
            Game.SpeedSlider.Value = Cfg.GetD("speed", 100);       // mode, speed and count-in are chosen on the song card
            Game.ApplyOpts();
            ShowScreen("game");
            Dialogs.Search.Close();
            var rec = Cfg.GetStrList("recent_songs"); string rk = SongCatalog.KeyFor(path);
            rec.Remove(rk); rec.Insert(0, rk); if (rec.Count > 40) rec.RemoveRange(40, rec.Count - 40);
            Cfg.SetList("recent_songs", rec);
            if (Player.HasLoop) Game.ClearLoop();
            Game.Restart();
        }

        public void ShowResult(RunSummary s) => Result.ShowSummary(s);

        public override void _Input(InputEvent e)
        {
            if (e is not InputEventKey k || !k.Pressed || k.Echo) return;
            if (k.Keycode == Key.F11 || (k.AltPressed && (k.Keycode == Key.Enter || k.Keycode == Key.KpEnter)))
            {
                SetFullscreen(!IsFullscreen);
                GetViewport().SetInputAsHandled();
                return;
            }
            if (Result.Visible && k.Keycode != Key.Escape) return;
            if (Screen == "game" && !Dialogs.AnyOpen && GetViewport().GuiGetFocusOwner() is not LineEdit && !k.CtrlPressed && !k.AltPressed)
            {
                Action shortcut = k.Keycode switch
                {
                    Key.H => Game.Hear, Key.N => Game.Skip, Key.L => Game.ToggleLoop,
                    Key.R => Game.Restart, Key.T => () => Dialogs.Tuner.OpenTuner(true), _ => null
                };
                if (shortcut != null) { shortcut(); GetViewport().SetInputAsHandled(); return; }
            }
            if (k.Keycode == Key.F && k.CtrlPressed && Screen == "lib" && !Dialogs.AnyOpen)
            {
                Lib.FocusSearch(); GetViewport().SetInputAsHandled(); return;
            }
            if (k.Keycode == Key.F && k.CtrlPressed && Screen == "game" && !Dialogs.AnyOpen) { Dialogs.OpenSearch(); GetViewport().SetInputAsHandled(); return; }
            if (k.Keycode == Key.Escape)
            {
                if (Result.Visible) Result.Hide();
                else if (Dialogs.Search.Lib.Preview != null || Dialogs.Search.Lib.Listening) Dialogs.Search.Lib.StopPreview();
                else if (Lib.Preview != null || Lib.Listening) Lib.StopPreview();
                else if (Dialogs.CloseTop()) { }
                else if (Screen == "game") Dialogs.OpenPause();
                else if (Screen == "lib" || Screen == "free") ShowScreen("menu");
                else if (Screen == "edit") Editor.RequestBack();
                GetViewport().SetInputAsHandled();
                return;
            }
            if ((k.Keycode == Key.Space || k.Keycode == Key.Pause) && Screen == "game" && !Dialogs.AnyOpen)
            {
                var f = GetViewport().GuiGetFocusOwner();
                if (f is LineEdit || f is TextEdit) return;
                Game.TogglePlay();
                GetViewport().SetInputAsHandled();
            }
        }

        public override void _Process(double dt)
        {
            if (_quitting) return;
            _frame++;
            double now = SongPlayer.NowS();
            Player.Update();
            if (Eng.ConsumeAsioReset()) Audio.RequestRestart();
            if (Audio.RestartT > 0.0 && Time.GetTicksMsec() / 1000.0 > Audio.RestartT) { Audio.RestartT = 0.0; Audio.RestartAudio(); }
            if (Eng.Running && Player.Playing && Screen == "game")
            {
                if (Mode == 1) Judge.CheckWait();
                else if (Mode == 2) Judge.CheckChallenge();
            }
            if (Player.Playing && Player.Waiting) Judge.CheckLearnDeadline();
            Audio.UpdateBacking();
            if (Eng.Running && !Player.Playing && !Result.Visible && Screen == "game" && Player.Track != null && !Dialogs.AnyOpen) Judge.CheckFree();
            else if (Judge.FreeJobs.Count > 0) Judge.FreeJobs = new();
            if (Screen == "game" && Eng.Running && Player.Track != null && !Dialogs.AnyOpen && !Result.Visible && Cfg.GetB("live_note", true))
                Live.Update(now);
            else if (Screen == "free" && Eng.Running && !Dialogs.AnyOpen)
                Live.Update(now, FreePlay.Track);
            else
                Live.Clear();
            if (Screen == "game") Game.Tick(_frame);
            else if (Screen == "free") FreePlay.Refresh();
            Control surface = Screen == "menu" && !Dialogs.AnyOpen && Cfg.GetB("guitar_nav", true) ? Menu : null;
            if (Screen == "lib" && !Dialogs.AnyOpen && Cfg.GetB("guitar_nav", true))
                surface = Lib;
            if (Screen == "game" && !Dialogs.Tuner.Visible && Cfg.GetB("practice_nav", false))
                surface = Dialogs.Pause.Visible ? Dialogs.Pause : Result.Visible ? Result : null;
            if (surface != _navSurface) { _navSurface = surface; _nav.Arm(now); }
            if (surface != null) _nav.Update(now);
            foreach (var d in Dialogs.All) if (d.Visible) d.Tick(now, _frame);
            if (VstRack.IsSupported && Eng.Vst.SlotCount > 0)
            {
                if (_frame % 10 == 0)
                {
                    double bpm = Screen == "game" && Song != null ? Song.BpmAt(Math.Max(Player.Pos, 0)) * Player.Speed : 120.0;
                    Eng.Vst.SetTransport(bpm, Screen == "game" && Player.Playing);
                }
                if (Eng.Vst.ConsumeAnyDirtyState()) _vstSaveT = now + 2.5;
                if (_vstSaveT > 0 && now >= _vstSaveT) { _vstSaveT = 0; _ = Dialogs.Amp.PersistVstRackAsync(); }
            }
            if (now - _saveT > 15.0) { _saveT = now; Songs.SaveState(); Cfg.SaveProgress(); }
            if (!_dbg.SimulatingInput) Audio.Watchdog(Time.GetTicksMsec() / 1000.0);
            _dbg.Tick(_frame);
        }

        public void SaveVstCached()
        {
            if (!VstRack.IsSupported) return;
            Cfg.SetNode("vst_rack", VstRack.ToJson(Eng.Vst.CaptureCachedConfigs()), false);
            Cfg.Set("vst_bypass_amp", Eng.BypassBaseAmp);
        }

        async void RequestQuit()
        {
            if (_quitting) return;
            _quitting = true;
            var tree = GetTree();
            try
            {
                Eng.Stop();
                SaveWindowMode();
                Songs.SaveState();
                Cfg.SaveProgress();
                // Stop monitoring before capturing state. An unresponsive plugin must
                // not prevent saving the other slots or the rest of the profile.
                if (VstRack.IsSupported && Eng.Vst.SlotCount > 0)
                    await Task.WhenAny(Eng.Vst.CaptureConfigsAsync(), Task.Delay(750));
                SaveVstCached();
                // Let the audio server release stopped streams before tree teardown.
                await ToSignal(tree.CreateTimer(0.05), SceneTreeTimer.SignalName.Timeout);
            }
            finally { tree.Quit(); }
        }

        public override void _Notification(int what)
        {
            if (what == NotificationWMCloseRequest) RequestQuit();
        }
    }
}
