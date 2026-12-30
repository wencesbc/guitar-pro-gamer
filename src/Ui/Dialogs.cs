using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace GuitarProGamer
{
    /// <summary>A modal window drawn over the app: dimmed backdrop + centered panel with title and close button.</summary>
    public partial class ModalWindow : Control
    {
        public string TitleText;
        protected PanelContainer Card;
        protected VBoxContainer Body;
        protected Label TitleLabel;
        protected readonly Main app;
        public event Action Closed;
        Control previousFocus;

        public ModalWindow(Main a, string title, Vector2? minSize = null)
        {
            app = a; TitleText = title; Theme = app.Theme;
            SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            MouseFilter = MouseFilterEnum.Stop;
            Visible = false;
            var dim = new ColorRect { Color = new Color("#030912ce"), MouseFilter = MouseFilterEnum.Stop };
            dim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            AddChild(dim);
            var center = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
            center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            AddChild(center);
            Card = new PanelContainer { CustomMinimumSize = minSize ?? new Vector2(560, 0) };
            Card.AddThemeStyleboxOverride("panel", Stage.Panel(new Vector4(25, 16, 25, 22)));
            center.AddChild(Card);
            var col = new VBoxContainer(); col.AddThemeConstantOverride("separation", 12);
            Card.AddChild(col);
            var head = UiSkin.Row(Stage.Mark(38));
            TitleLabel = Stage.Heading(title, 33); TitleLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            head.AddChild(TitleLabel);
            head.AddChild(UiSkin.IconBtn("close", I18n.T("Close"), Close, false, 40, 36));
            col.AddChild(head);
            col.AddChild(new HSeparator());
            Body = new VBoxContainer(); Body.AddThemeConstantOverride("separation", 10);
            col.AddChild(Body);
        }

        public virtual void OnOpen() { }
        public virtual void OnClose() { }
        public virtual void Tick(double now, int frame) { }

        public void Open()
        {
            app.Lib.StopPreview();
            app.Dialogs.Search.Lib.StopPreview();
            if (app.Player != null && app.Player.Playing) app.Player.Pause();
            if (!Visible) previousFocus = GetViewport().GuiGetFocusOwner();
            Visible = true;
            MoveToFront();
            app.Dialogs.UpdateFocus();
            foreach (var b in Body.FindChildren("*", "Button", true, false).OfType<Button>())
                b.FocusMode = FocusModeEnum.All;
            OnOpen();
            if (GetViewport().GuiGetFocusOwner() == null)
                Body.FindChildren("*", "Control", true, false).OfType<Control>()
                    .FirstOrDefault(c => c.IsVisibleInTree() && c.GetFocusModeWithOverride() == FocusModeEnum.All
                        && c is not BaseButton { Disabled: true })?.GrabFocus();
            Card.Modulate = new Color(1, 1, 1, .5f);
            CreateTween().TweenProperty(Card, "modulate", Colors.White, .12);
        }

        public void Close()
        {
            if (!Visible) return;
            Visible = false;
            app.Dialogs.UpdateFocus();
            if (IsInstanceValid(previousFocus) && previousFocus.IsVisibleInTree() &&
                previousFocus.GetFocusModeWithOverride() != FocusModeEnum.None)
                previousFocus.GrabFocus();
            previousFocus = null;
            OnClose();
            Closed?.Invoke();
        }

        // --------- small helpers for subclasses
        protected Control Labeled(string label, Control c, int labelW = 212)
        {
            var r = UiSkin.Row(UiSkin.Lbl(I18n.T(label), 14, Stage.Muted).With(l => l.CustomMinimumSize = new Vector2(labelW, 0)), c);
            if (c.SizeFlagsHorizontal == SizeFlags.Fill) c.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            return r;
        }

        protected CheckBox Check(string text, string key, bool def, Action<bool> after = null)
        {
            var c = new CheckBox { Text = I18n.T(text), ButtonPressed = Cfg.GetB(key, def), FocusMode = FocusModeEnum.None };
            c.Toggled += v => { Cfg.Set(key, v); after?.Invoke(v); };
            return c;
        }

        protected OptionButton Option(IEnumerable<string> items, int sel, Action<int> onSel)
        {
            var o = new OptionButton { FocusMode = FocusModeEnum.None, SizeFlagsHorizontal = SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(240, 36) };
            foreach (var i in items) o.AddItem(I18n.T(i));
            o.Select(Math.Clamp(sel, 0, Math.Max(o.ItemCount - 1, 0)));
            o.ItemSelected += i => onSel((int)i);
            return o;
        }
    }

    public static class ControlExt
    {
        public static T With<T>(this T c, Action<T> f) where T : Control { f(c); return c; }
    }

    /// <summary>All the navigation windows of the app: pause menu, in-game search, file dialog and the tool windows.</summary>
    public class Dialogs
    {
        readonly Main app;
        public PauseDialog Pause; public OptionsDialog Options; public SettingsDialog Settings; public AmpDialog Amp; public VstPickerDialog VstPicker;
        public LibraryManager Manager; public TunerDialog Tuner; public TrainerDialog Trainer; public ConverterDialog Conv; public SearchDialog Search; public AudioSyncDialog AudioSync;
        public FileDialog OpenDlg;
        public List<ModalWindow> All = new();

        public Dialogs(Main a) { app = a; }

        public void Build(Control parent)
        {
            Pause = new PauseDialog(app); Options = new OptionsDialog(app); Settings = new SettingsDialog(app); Amp = new AmpDialog(app); VstPicker = new VstPickerDialog(app);
            Tuner = new TunerDialog(app); Trainer = new TrainerDialog(app); Conv = new ConverterDialog(app); Search = new SearchDialog(app); Manager = new LibraryManager(app);
            Manager.Closed += () =>
            {
                if (!Manager.Changed) return;
                if (app.Lib.Visible) app.Lib.Refresh();
                if (Search.Visible) Search.Lib.Refresh();
            };
            AudioSync = new AudioSyncDialog(app);
            All.AddRange(new ModalWindow[] { Manager, Pause, Options, Settings, Amp, VstPicker, Tuner, Trainer, Conv, Search, AudioSync });
            foreach (var m in All) parent.AddChild(m);
            OpenDlg = new FileDialog
            {
                Theme = app.Theme,
                FileMode = FileDialog.FileModeEnum.OpenFile, Access = FileDialog.AccessEnum.Filesystem, Title = I18n.T("Open a Guitar Pro song"),
                Filters = new[] { "*.gp3,*.gp4,*.gp5,*.gpx,*.gp,*.rsong ; " + I18n.T("Guitar Pro and converted songs") }, UseNativeDialog = false
            };
            OpenDlg.FileSelected += p => app.Songs.OpenExternal(p);
            parent.AddChild(OpenDlg);
        }

        public void Show(ModalWindow w) => w.Open();
        public void OpenPause() => Pause.Open();
        public void OpenSearch() => Search.Open();

        /// <summary>Closes the top-most open window (for Esc). Returns true if there was one.</summary>
        public bool CloseTop()
        {
            var top = All.Where(w => w.Visible).MaxBy(w => w.GetIndex());
            if (top != null) { top.Close(); return true; }
            return false;
        }

        // Keep keyboard focus on the topmost dialog, including nested tuner/settings.
        internal void UpdateFocus()
        {
            var top = All.Where(w => w.Visible).MaxBy(w => w.GetIndex());
            app.UiRoot.FocusBehaviorRecursive = top == null ? Control.FocusBehaviorRecursiveEnum.Inherited : Control.FocusBehaviorRecursiveEnum.Disabled;
            foreach (var window in All)
                window.FocusBehaviorRecursive = window == top ? Control.FocusBehaviorRecursiveEnum.Enabled : Control.FocusBehaviorRecursiveEnum.Inherited;
        }

        public bool AnyOpen => All.Any(w => w.Visible);
    }

    // ==================================================================== pause menu
    public partial class PauseDialog : ModalWindow
    {
        readonly Button resume, loop, more;
        readonly Label song, bar;
        readonly VBoxContainer tools = UiSkin.Col(6);
        public PauseDialog(Main a) : base(a, I18n.T("Paused"), new Vector2(590, 0))
        {
            Button Item(string text, string icon, Action act)
            {
                var b = UiSkin.Btn(I18n.T(text), () => { Close(); act(); }, icon);
                b.FocusMode = FocusModeEnum.All;
                b.CustomMinimumSize = new Vector2(0, 42);
                b.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                return b;
            }
            song = Stage.Heading("", 23);
            song.Uppercase = false;
            song.ClipText = true;
            song.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            song.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            bar = UiSkin.Lbl("", 15, Stage.Mint);
            Body.AddChild(Stage.Group(UiSkin.Row(song, bar)));
            resume = Item("Resume", "play", app.Game.TogglePlay);
            Stage.ActionStyle(resume, 25);
            resume.CustomMinimumSize = new Vector2(0, 56);
            Body.AddChild(resume);
            loop = Item("Practice this bar", "trainer", () => { app.Game.ToggleLoop(); app.Game.TogglePlay(); });
            Body.AddChild(UiSkin.Row(loop, Item("Restart this pass", "skip", app.Game.Restart)));
            Body.AddChild(UiSkin.Row(Item("Song options", "sliders", () => app.Dialogs.Options.Open()),
                Item("Choose another song", "folder", () => app.ShowScreen("lib"))));
            Body.AddChild(UiSkin.Row(Item("Tuner", "tuner", () => app.Dialogs.Tuner.OpenTuner(true)),
                Item("Amp and sounds", "amp", () => app.Dialogs.Amp.Open())));
            more = UiSkin.Btn(I18n.T("More tools"), () => tools.Visible = !tools.Visible, "menu", true);
            more.FocusMode = FocusModeEnum.All;
            Body.AddChild(more);
            tools.AddChild(Item("Edit this song (notes, audio)", "save", () => app.Editor.OpenCurrent("game")));
            tools.AddChild(Item("Chord trainer", "trainer", () => app.Dialogs.Trainer.Open()));
            tools.AddChild(Item("Settings", "gear", () => app.Dialogs.Settings.Open()));
            tools.AddChild(Item("Open a file…", "folder", () => app.Dialogs.OpenDlg.PopupCenteredRatio(0.7f)));
            Body.AddChild(tools);
            Body.AddChild(Item("Main menu", "home", () => app.ShowScreen("menu")));
        }

        public override void OnOpen()
        {
            song.Text = song.TooltipText = app.Song?.Title ?? "";
            var p = app.Player;
            bar.Text = p.Track == null ? "" : I18n.F("Bar %d of %d",
                Math.Max(1, p.Track.Measures.FindLastIndex(m => m.Start <= p.Pos) + 1), p.Track.Measures.Count) + $"  ·  {app.SpeedPct:0} %";
            tools.Hide(); more.SetPressedNoSignal(false);
            loop.Text = I18n.T(app.Player.HasLoop ? "Exit loop" : "Practice this bar");
            resume.GrabFocus();
        }
    }

    // ==================================================================== song options
    public partial class OptionsDialog : ModalWindow
    {
        CheckBox _loopOn, _adaptTuning; SpinBox _a, _b;
        OptionButton _order, _colors, _diff;

        public OptionsDialog(Main a) : base(a, I18n.T("Song options"), new Vector2(700, 0))
        {
            var aids = UiSkin.Col(6);
            Body.AddChild(Stage.Group(aids));
            aids.AddChild(Check("Raise the speed when a pass is 90 % or better", "auto_speed", false));
            aids.AddChild(Check("Hide the controls while playing", "immersive", true));
            aids.AddChild(Check("Show the fret number on the notes", "note_numbers", true));
            _adaptTuning = Check("Adapt songs to my guitar's tuning", "adapt_tuning", false, _ => app.Songs.OnTrack());
            aids.AddChild(_adaptTuning);
            aids.AddChild(Check("Show what you are playing on the fretboard", "live_note", true, v => { if (!v) app.Live?.Clear(); }));
            _order = Option(new[] { "Thick string on top", "Thin string on top" }, Cfg.GetB("thick_top", true) ? 0 : 1, i => { Cfg.Set("thick_top", i == 0); app.Game.ApplyOpts(); });
            Body.AddChild(Labeled("String order", _order));
            _colors = Option(new[] { "Colors: classic", "Colors: alternative" }, Cfg.GetS("colors", "a") == "a" ? 0 : 1, i => { Cfg.Set("colors", i == 0 ? "a" : "b"); app.Game.ApplyOpts(); });
            Body.AddChild(Labeled("String colors", _colors));
            var zoom = UiSkin.Slider(0.4, 3.0, Cfg.GetD("zoom", 1.0), 0.05, 220);
            zoom.ValueChanged += v => { Cfg.Set("zoom", v); app.Game.ApplyOpts(); };
            Body.AddChild(Labeled("Note spacing (zoom)", zoom));
            _diff = Option(new[] { "Difficulty: original", "Difficulty: easier (open chords)", "Difficulty: easiest (single notes)" }, Cfg.GetI("easy", 0), i => { Cfg.Set("easy", i); app.Songs.OnTrack(); });
            Body.AddChild(Labeled("Difficulty", _diff));
            Body.AddChild(new HSeparator());
            _loopOn = Check("Repeat bars", "loop_on", false, _ => UpdateRange());
            _a = new SpinBox { MinValue = 1, MaxValue = 999, Value = Cfg.GetI("loop_a", 1) };
            _b = new SpinBox { MinValue = 1, MaxValue = 999, Value = Cfg.GetI("loop_b", 4) };
            _a.ValueChanged += v => { if (_b.Value < v) _b.SetValueNoSignal(v); UpdateRange(); };
            _b.ValueChanged += v => { if (_a.Value > v) _a.SetValueNoSignal(v); UpdateRange(); };
            Body.AddChild(Stage.Group(UiSkin.Row(_loopOn, UiSkin.Lbl(I18n.T("from bar"), 14, Stage.Muted), _a, UiSkin.Lbl(I18n.T("to"), 14, Stage.Muted), _b)));
            Body.AddChild(UiSkin.Lbl(I18n.T("Tip: drag across the bar strip at the top to choose a block; double-click it to clear."), 12, Stage.Muted));
        }

        void UpdateRange()
        {
            if (_loopOn.ButtonPressed) app.Game.SetLoop((int)_a.Value, (int)_b.Value);
            else if (app.Player.HasLoop) app.Game.ClearLoop();
        }

        public override void OnOpen()
        {
            int n = app.Shown?.Measures.Count ?? 999;
            _a.SetValueNoSignal(1); _b.SetValueNoSignal(1);
            _a.MaxValue = n; _b.MaxValue = n;
            _a.SetValueNoSignal(Cfg.GetI("loop_a", 1)); _b.SetValueNoSignal(Cfg.GetI("loop_b", 4));
            _loopOn.SetPressedNoSignal(Cfg.GetB("loop_on", false));
            _adaptTuning.SetPressedNoSignal(Cfg.GetB("adapt_tuning", false));
        }
    }

    // ==================================================================== settings
    public partial class SettingsDialog : ModalWindow
    {
        OptionButton _guitarTuning;
        readonly List<int[]> _guitarTunings = new();
        bool _fillingTuning;
        public OptionButton DriverBox, InBox, AsioChanBox, OutBox, BufferBox, RateBox; public HSlider GateSlider; public GateBar GateMeter; public Label Status; OptionButton _spec;
        Control _asioRow, _deviceFormatRow; Button _asioPanelBtn;
        readonly List<string> _asioChanIds = new();
        readonly List<string> _asioOutChanIds = new();
        bool _filling, _hasAsioDrivers, _hasDuplexDevices;
        string _lastMode = AudioEngine.DriverDefault;

        static bool HasAltDriver => AsioSession.IsSupported || JackSession.IsSupported || CoreAudioSession.IsSupported;

        public string SelectedDriverMode
        {
            get
            {
                if (DriverBox != null && DriverBox.Selected == 1)
                {
                    if (AsioSession.IsSupported) return AudioEngine.DriverAsio;
                    if (CoreAudioSession.IsSupported) return AudioEngine.DriverCoreAudio;
                    if (JackSession.IsSupported) return AudioEngine.DriverJack;
                }
                return AudioEngine.DriverDefault;
            }
        }

        public bool IsAsioSelected => SelectedDriverMode == AudioEngine.DriverAsio;
        bool IsCoreAudioSelected => SelectedDriverMode == AudioEngine.DriverCoreAudio;
        bool HasDeviceFormat => IsCoreAudioSelected || SelectedDriverMode == AudioEngine.DriverJack;
        static string DeviceKey => CoreAudioSession.IsSupported ? "ca_" : "jack_";
        static int[] BufferSizes => CoreAudioSession.IsSupported ? CoreAudioSession.StandardBufferSizes : JackSession.StandardBufferSizes;
        static int[] SampleRates => CoreAudioSession.IsSupported ? CoreAudioSession.StandardSampleRates : JackSession.StandardSampleRates;
        public bool IsDuplexSelected => IsAsioSelected || HasDeviceFormat;

        public string SelectedInputName => InBox.ItemCount > 0 && InBox.Selected >= 0 && (!IsAsioSelected || _hasAsioDrivers) && (!HasDeviceFormat || _hasDuplexDevices)
            ? InBox.GetItemText(InBox.Selected)
            : "";

        public string SelectedAsioChannel => IsDuplexSelected && AsioChanBox != null && AsioChanBox.Selected >= 0 && AsioChanBox.Selected < _asioChanIds.Count
            ? _asioChanIds[AsioChanBox.Selected]
            : Cfg.GetS(HasDeviceFormat ? DeviceKey + "in_ch" : "asio_in_ch", "0");

        public string SelectedAsioOutputChannel => IsAsioSelected && OutBox != null && OutBox.Selected >= 0 && OutBox.Selected < _asioOutChanIds.Count
            ? _asioOutChanIds[OutBox.Selected]
            : IsAsioSelected ? Cfg.GetS("asio_out_ch", "0+1") : "0+1";

        public int SelectedBufferSize => HasDeviceFormat && BufferBox != null && BufferBox.Selected >= 0 && BufferBox.Selected < BufferSizes.Length
            ? BufferSizes[BufferBox.Selected]
            : Cfg.GetI(DeviceKey + "buf", 128);

        public int SelectedSampleRate => HasDeviceFormat && RateBox != null && RateBox.Selected >= 0 && RateBox.Selected < SampleRates.Length
            ? SampleRates[RateBox.Selected]
            : Cfg.GetI(DeviceKey + "rate", 48000);

        public SettingsDialog(Main a) : base(a, I18n.T("Settings"), new Vector2(780, 0))
        {
            InBox = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None, CustomMinimumSize = new Vector2(300, 36) };
            OutBox = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None, CustomMinimumSize = new Vector2(300, 36) };
            InBox.ItemSelected += _ =>
            {
                if (_filling) return;
                if (IsDuplexSelected) RefreshAsioChannels();
                app.Audio.RequestRestart();
            };
            OutBox.ItemSelected += _ => { if (!_filling) app.Audio.RequestRestart(); };
            InBox.FitToLongestItem = OutBox.FitToLongestItem = false;
            InBox.ClipText = OutBox.ClipText = true;
            var audio = UiSkin.Col(8);
            Body.AddChild(Stage.Group(audio));
            if (HasAltDriver)
            {
                DriverBox = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None, CustomMinimumSize = new Vector2(300, 36) };
                if (AsioSession.IsSupported)
                {
                    DriverBox.AddItem(I18n.T("Windows (WASAPI)"));
                    DriverBox.AddItem(I18n.T("ASIO"));
                }
                else if (CoreAudioSession.IsSupported)
                {
                    DriverBox.AddItem(I18n.T("macOS (Godot)"));
                    DriverBox.AddItem(I18n.T("CoreAudio (low latency)"));
                }
                else
                {
                    DriverBox.AddItem(I18n.T("Linux (PulseAudio / PipeWire)"));
                    DriverBox.AddItem(I18n.T("JACK / PipeWire (low latency)"));
                }
                DriverBox.ItemSelected += _ =>
                {
                    if (_filling) return;
                    if (_lastMode == AudioEngine.DriverDefault)
                    {
                        if (InBox.ItemCount > 0 && InBox.Selected >= 0)
                            Cfg.Set("in_dev", InBox.GetItemText(InBox.Selected), false);
                        if (OutBox.ItemCount > 0 && OutBox.Selected >= 0)
                            Cfg.Set("out_dev", OutBox.GetItemText(OutBox.Selected), false);
                    }
                    else if (_lastMode == AudioEngine.DriverAsio)
                    {
                        if (_hasAsioDrivers && InBox.ItemCount > 0 && InBox.Selected >= 0)
                            Cfg.Set("asio_driver", InBox.GetItemText(InBox.Selected), false);
                        if (AsioChanBox != null && !AsioChanBox.Disabled && AsioChanBox.Selected >= 0 && AsioChanBox.Selected < _asioChanIds.Count)
                            Cfg.Set("asio_in_ch", _asioChanIds[AsioChanBox.Selected], false);
                        if (OutBox != null && !OutBox.Disabled && OutBox.Selected >= 0 && OutBox.Selected < _asioOutChanIds.Count)
                            Cfg.Set("asio_out_ch", _asioOutChanIds[OutBox.Selected], false);
                    }
                    else if (_lastMode == AudioEngine.DriverJack || _lastMode == AudioEngine.DriverCoreAudio)
                    {
                        if (_hasDuplexDevices && InBox.ItemCount > 0 && InBox.Selected >= 0)
                            Cfg.Set(DeviceKey + "in_dev", InBox.GetItemText(InBox.Selected), false);
                        if (AsioChanBox != null && !AsioChanBox.Disabled && AsioChanBox.Selected >= 0 && AsioChanBox.Selected < _asioChanIds.Count)
                            Cfg.Set(DeviceKey + "in_ch", _asioChanIds[AsioChanBox.Selected], false);
                        if (OutBox != null && !OutBox.Disabled && OutBox.ItemCount > 0 && OutBox.Selected >= 0)
                            Cfg.Set(DeviceKey + "out_dev", OutBox.GetItemText(OutBox.Selected), false);
                        if (BufferBox != null && BufferBox.Selected >= 0 && BufferBox.Selected < BufferSizes.Length)
                            Cfg.Set(DeviceKey + "buf", BufferSizes[BufferBox.Selected], false);
                        if (RateBox != null && RateBox.Selected >= 0 && RateBox.Selected < SampleRates.Length)
                            Cfg.Set(DeviceKey + "rate", SampleRates[RateBox.Selected], false);
                    }
                    _lastMode = SelectedDriverMode;
                    _filling = true;
                    try { FillInputDevices(); FillOutputDevices(); }
                    finally { _filling = false; }
                    RefreshAsioChannels();
                    app.Audio.RequestRestart();
                };
                audio.AddChild(Labeled("Audio driver", DriverBox));
            }
            audio.AddChild(Labeled("Guitar input", InBox));
            if (HasAltDriver)
            {
                AsioChanBox = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None, CustomMinimumSize = new Vector2(200, 36), FitToLongestItem = false, ClipText = true };
                AsioChanBox.ItemSelected += _ => { if (!_filling) app.Audio.RequestRestart(); };
                _asioPanelBtn = UiSkin.Btn(I18n.T("ASIO panel…"), () => app.Eng.OpenAsioControlPanel(), "sliders");
                _asioPanelBtn.Visible = AsioSession.IsSupported;
                _asioRow = Labeled("Input channel", UiSkin.Row(AsioChanBox, _asioPanelBtn));
                audio.AddChild(_asioRow);
            }
            FillDevices();
            audio.AddChild(Labeled("Audio output", OutBox));
            if (JackSession.IsSupported || CoreAudioSession.IsSupported)
            {
                BufferBox = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None, CustomMinimumSize = new Vector2(140, 36) };
                foreach (int sz in BufferSizes)
                    BufferBox.AddItem(sz > 0 ? I18n.F("%d samples", sz) : I18n.T("Auto (system)"));
                BufferBox.ItemSelected += _ => { if (!_filling) app.Audio.RequestRestart(); };

                RateBox = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None, CustomMinimumSize = new Vector2(140, 36) };
                foreach (int sr in SampleRates)
                    RateBox.AddItem(sr > 0 ? $"{sr / 1000.0:0.#} kHz" : I18n.T("Auto (system)"));
                RateBox.ItemSelected += _ => { if (!_filling) app.Audio.RequestRestart(); };

                _deviceFormatRow = Labeled("Buffer / sample rate", UiSkin.Row(BufferBox, RateBox));
                audio.AddChild(_deviceFormatRow);
                FillDeviceFormat();
            }
            var lat = UiSkin.Slider(0, 200, Cfg.GetD("latency_ms", 30), 1, 200);
            lat.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            var lv = UiSkin.Lbl($"{(int)Cfg.GetD("latency_ms", 30)} ms", 14, Stage.Paper);
            lat.ValueChanged += v => { Cfg.Set("latency_ms", v); lv.Text = $"{(int)v} ms"; };
            audio.AddChild(Labeled("Latency compensation", UiSkin.Row(lat, lv)));
            GateSlider = UiSkin.Slider(-70, -10, Cfg.GetD("gate_db2", -70.0), 1, 200);
            GateSlider.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            var gv = UiSkin.Lbl("", 14, Stage.Paper);
            gv.CustomMinimumSize = lv.CustomMinimumSize = new Vector2(94, 0);
            void Gt(double v) => gv.Text = v <= -70 ? I18n.T("off") : $"{(int)v} dB";
            Gt(GateSlider.Value);
            GateSlider.ValueChanged += v => { Cfg.Set("gate_db2", v); Gt(v); };
            GateMeter = new GateBar { CustomMinimumSize = new Vector2(200, 14), SizeFlagsVertical = SizeFlags.ShrinkCenter };
            audio.AddChild(Labeled("Minimum level to count", UiSkin.Row(GateSlider, gv)));
            audio.AddChild(Labeled("Your input level", GateMeter));
            var codes = I18n.Langs.Keys.ToList();
            Body.AddChild(Labeled("Language", Option(I18n.Langs.Values.Select(x => x), codes.IndexOf(I18n.Lang), i =>
            {
                I18n.SetLang(codes[i]); app.Songs.SaveState();
                app.CallDeferred(nameof(Main.ReloadScene));
            })));
            var fs = new CheckBox { Text = I18n.T("Fullscreen (F11)"), ButtonPressed = Cfg.GetB("fullscreen", true), FocusMode = FocusModeEnum.None };
            fs.Toggled += v => app.SetFullscreen(v);
            app.FullscreenChanged += v => fs.SetPressedNoSignal(v);
            Body.AddChild(Labeled("Display", fs));
            _guitarTuning = new OptionButton { FocusMode = FocusModeEnum.None, SizeFlagsHorizontal = SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(240, 36) };
            _guitarTuning.ItemSelected += i =>
            {
                if (_fillingTuning || i < 0 || i >= _guitarTunings.Count) return;
                Cfg.SetList("guitar_tuning", _guitarTunings[(int)i]);
                if (app.Song != null) app.Songs.OnTrack();
                else app.Audio.UpdateWarn();
                if (app.Lib.Visible) app.Lib.Refresh();
            };
            FillGuitarTuning();
            Body.AddChild(Labeled("My guitar tuning", _guitarTuning));
            Body.AddChild(Labeled("Guitar", UiSkin.Col(4,
                Check("Use guitar in menu and library", "guitar_nav", true),
                Check("Use guitar in pause and results", "practice_nav", false))));
            Body.AddChild(Labeled("Frame rate", Option(new[] { "Screen refresh (V-Sync)", "60 fps", "120 fps", "144 fps", "240 fps (no V-Sync)" }, Cfg.GetI("fps", 0), i => { Cfg.Set("fps", i); ApplyFps(); })));
            _spec = Option(new[] { "Spectrogram: amp output", "Spectrogram: raw input" }, Cfg.GetS("spec_src", "out") == "out" ? 0 : 1, i => Cfg.Set("spec_src", i == 0 ? "out" : "in"));
            Body.AddChild(Labeled("Spectrogram source", _spec));
            var sens = UiSkin.Slider(-110, -40, Cfg.GetD("sens", -85.0), 1, 220);
            sens.ValueChanged += v => { app.Game.Spectro.SensDb = v; Cfg.Set("sens", v); };
            Body.AddChild(Labeled("Spectrogram sensitivity", sens));
            Status = UiSkin.Lbl("", 13, Stage.Mint);
            Status.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            Status.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            audio.AddChild(UiSkin.Row(UiSkin.Btn(I18n.T("Restart audio"), () => app.Audio.RestartAudio(), "signal"), Status));
        }

        public void SaveAudioSettings()
        {
            if (HasAltDriver)
                Cfg.Set("audio_driver", SelectedDriverMode, false);
            if (IsAsioSelected)
            {
                if (_hasAsioDrivers && InBox.ItemCount > 0 && InBox.Selected >= 0)
                    Cfg.Set("asio_driver", InBox.GetItemText(InBox.Selected), false);
                if (AsioChanBox != null && !AsioChanBox.Disabled && AsioChanBox.Selected >= 0 && AsioChanBox.Selected < _asioChanIds.Count)
                    Cfg.Set("asio_in_ch", _asioChanIds[AsioChanBox.Selected], false);
                if (OutBox != null && !OutBox.Disabled && OutBox.Selected >= 0 && OutBox.Selected < _asioOutChanIds.Count)
                    Cfg.Set("asio_out_ch", _asioOutChanIds[OutBox.Selected], false);
            }
            else if (HasDeviceFormat)
            {
                if (_hasDuplexDevices && InBox.ItemCount > 0 && InBox.Selected >= 0)
                    Cfg.Set(DeviceKey + "in_dev", InBox.GetItemText(InBox.Selected), false);
                if (AsioChanBox != null && !AsioChanBox.Disabled && AsioChanBox.Selected >= 0 && AsioChanBox.Selected < _asioChanIds.Count)
                    Cfg.Set(DeviceKey + "in_ch", _asioChanIds[AsioChanBox.Selected], false);
                if (OutBox != null && !OutBox.Disabled && OutBox.ItemCount > 0 && OutBox.Selected >= 0)
                    Cfg.Set(DeviceKey + "out_dev", OutBox.GetItemText(OutBox.Selected), false);
                if (BufferBox != null && BufferBox.Selected >= 0 && BufferBox.Selected < BufferSizes.Length)
                    Cfg.Set(DeviceKey + "buf", BufferSizes[BufferBox.Selected], false);
                if (RateBox != null && RateBox.Selected >= 0 && RateBox.Selected < SampleRates.Length)
                    Cfg.Set(DeviceKey + "rate", SampleRates[RateBox.Selected], false);
            }
            else
            {
                if (InBox.ItemCount > 0 && InBox.Selected >= 0)
                    Cfg.Set("in_dev", InBox.GetItemText(InBox.Selected), false);
                if (OutBox.ItemCount > 0 && OutBox.Selected >= 0)
                    Cfg.Set("out_dev", OutBox.GetItemText(OutBox.Selected), false);
            }
            Cfg.SaveSettings();
        }

        void FillInputDevices()
        {
            InBox.Clear();
            if (IsAsioSelected)
            {
                var drivers = app.Eng.AsioDrivers();
                _hasAsioDrivers = drivers.Length > 0;
                if (!_hasAsioDrivers)
                {
                    InBox.AddItem(I18n.T("No ASIO drivers found"));
                    InBox.Select(0);
                    InBox.Disabled = true;
                    return;
                }
                InBox.Disabled = false;
                string wantAsio = Cfg.GetS("asio_driver", ""); int asioSel = 0;
                for (int i = 0; i < drivers.Length; i++)
                {
                    InBox.AddItem(drivers[i].Name);
                    if (string.Equals(drivers[i].Name, wantAsio, StringComparison.OrdinalIgnoreCase)) asioSel = i;
                }
                InBox.Select(asioSel);
                return;
            }
            if (HasDeviceFormat)
            {
                var devices = IsCoreAudioSelected
                    ? app.Eng.CoreAudioInputDevices().Select(d => d.Name).ToArray()
                    : app.Eng.JackInputDevices().Select(d => d.Name).ToArray();
                _hasDuplexDevices = devices.Length > 0;
                if (!_hasDuplexDevices)
                {
                    InBox.AddItem(I18n.T(IsCoreAudioSelected ? "No CoreAudio input devices found" : "No JACK input devices found"));
                    InBox.Select(0);
                    InBox.Disabled = true;
                    return;
                }
                InBox.Disabled = false;
                string wanted = Cfg.GetS(DeviceKey + "in_dev", ""); int deviceIndex = 0;
                for (int i = 0; i < devices.Length; i++)
                {
                    InBox.AddItem(devices[i]);
                    if (string.Equals(devices[i], wanted, StringComparison.OrdinalIgnoreCase) ||
                        (wanted == "" && ((IsCoreAudioSelected && devices[i].Contains("Audient", StringComparison.OrdinalIgnoreCase)) ||
                                            devices[i].Contains("Scarlett", StringComparison.OrdinalIgnoreCase) ||
                                            devices[i].Contains("Focusrite", StringComparison.OrdinalIgnoreCase) ||
                                            devices[i].Contains("Hercules", StringComparison.OrdinalIgnoreCase) ||
                                            devices[i].Contains("Rocksmith", StringComparison.OrdinalIgnoreCase))))
                        deviceIndex = i;
                }
                InBox.Select(deviceIndex);
                return;
            }
            InBox.Disabled = false;
            var ins = app.Eng.InputDevices();
            string wantIn = Cfg.GetS("in_dev", ""); int sel = 0;
            for (int i = 0; i < ins.Length; i++)
            {
                InBox.AddItem(ins[i]);
                if (ins[i] == wantIn || (wantIn == "" && (ins[i].Contains("Hercules") || ins[i].Contains("Rocksmith")))) sel = i;
            }
            if (ins.Length > 0) InBox.Select(sel);
        }

        void FillOutputDevices()
        {
            OutBox.Clear();
            _asioOutChanIds.Clear();
            if (IsAsioSelected) return;
            if (HasDeviceFormat)
            {
                var devices = IsCoreAudioSelected
                    ? app.Eng.CoreAudioOutputDevices().Select(d => d.Name).ToArray()
                    : app.Eng.JackOutputDevices().Select(d => d.Name).ToArray();
                if (devices.Length == 0)
                {
                    OutBox.AddItem(I18n.T(IsCoreAudioSelected ? "No CoreAudio output devices found" : "No JACK output devices found"));
                    OutBox.Select(0);
                    OutBox.Disabled = true;
                    return;
                }
                OutBox.Disabled = false;
                string wantedOut = Cfg.GetS(DeviceKey + "out_dev", ""); int deviceIndex = 0;
                for (int i = 0; i < devices.Length; i++)
                {
                    OutBox.AddItem(devices[i]);
                    if (string.Equals(devices[i], wantedOut, StringComparison.OrdinalIgnoreCase) ||
                        (wantedOut == "" && ((IsCoreAudioSelected && devices[i].Contains("Audient", StringComparison.OrdinalIgnoreCase)) ||
                                            devices[i].Contains("Scarlett", StringComparison.OrdinalIgnoreCase) ||
                                               devices[i].Contains("Focusrite", StringComparison.OrdinalIgnoreCase))))
                        deviceIndex = i;
                }
                OutBox.Select(deviceIndex);
                return;
            }
            OutBox.Disabled = false;
            var outs = app.Eng.OutputDevices();
            string wantOut = Cfg.GetS("out_dev", ""); int sel = 0;
            for (int i = 0; i < outs.Length; i++) { OutBox.AddItem(outs[i]); if (outs[i] == wantOut) sel = i; }
            if (outs.Length > 0) OutBox.Select(sel);
        }

        public void RefreshAsioChannels()
        {
            if (_deviceFormatRow != null) _deviceFormatRow.Visible = HasDeviceFormat;
            if (!HasAltDriver || _asioRow == null) return;
            _asioRow.Visible = IsDuplexSelected;
            if (!IsDuplexSelected) return;
            bool prevFilling = _filling;
            _filling = true;
            try
            {
                AsioChanBox.Clear();
                _asioChanIds.Clear();
                _asioPanelBtn.Visible = IsAsioSelected;
                if (HasDeviceFormat)
                {
                    string activeDevice = IsCoreAudioSelected ? app.Eng.ActiveCoreAudioInputDevice : app.Eng.ActiveJackInputDevice;
                    string activeChannel = IsCoreAudioSelected ? app.Eng.ActiveCoreAudioChannel : app.Eng.ActiveJackChannel;
                    if (activeDevice != "" && string.Equals(activeDevice, SelectedInputName, StringComparison.OrdinalIgnoreCase))
                    {
                        var choices = AsioChannelChoice.BuildInputChoices(IsCoreAudioSelected ? app.Eng.CoreAudioInputChannels() : app.Eng.JackInputChannels());
                        string wantCh = Cfg.GetS(DeviceKey + "in_ch", activeChannel);
                        int sel = 0;
                        for (int i = 0; i < choices.Count; i++)
                        {
                            AsioChanBox.AddItem(choices[i].Label);
                            _asioChanIds.Add(choices[i].Id);
                            if (choices[i].Id == activeChannel || (sel == 0 && choices[i].Id == wantCh)) sel = i;
                        }
                        AsioChanBox.Disabled = choices.Count == 0;
                        if (choices.Count > 0) AsioChanBox.Select(sel);
                    }
                    else
                    {
                        string wantCh = Cfg.GetS(DeviceKey + "in_ch", "0");
                        string label = int.TryParse(wantCh, out int idx) && idx >= 0 ? (idx + 1).ToString() : (string.IsNullOrWhiteSpace(wantCh) ? "—" : wantCh);
                        AsioChanBox.AddItem(label);
                        _asioChanIds.Add(wantCh);
                        AsioChanBox.Select(0);
                        AsioChanBox.Disabled = true;
                    }
                    return;
                }
                OutBox.Clear();
                _asioOutChanIds.Clear();
                bool activeMatch = app.Eng.UsingAsio && string.Equals(app.Eng.ActiveAsioDriver, SelectedInputName, StringComparison.OrdinalIgnoreCase);
                _asioPanelBtn.Disabled = !activeMatch;
                if (activeMatch)
                {
                    var choices = AsioChannelChoice.BuildInputChoices(app.Eng.AsioInputChannels());
                    string wantCh = Cfg.GetS("asio_in_ch", app.Eng.ActiveAsioChannel);
                    int sel = 0;
                    for (int i = 0; i < choices.Count; i++)
                    {
                        AsioChanBox.AddItem(choices[i].Label);
                        _asioChanIds.Add(choices[i].Id);
                        if (choices[i].Id == app.Eng.ActiveAsioChannel || (sel == 0 && choices[i].Id == wantCh)) sel = i;
                    }
                    AsioChanBox.Disabled = choices.Count == 0;
                    if (choices.Count > 0) AsioChanBox.Select(sel);

                    var outChoices = AsioChannelChoice.BuildOutputChoices(app.Eng.AsioOutputChannels());
                    string wantOutCh = Cfg.GetS("asio_out_ch", app.Eng.ActiveAsioOutputChannel);
                    int outSel = 0;
                    for (int i = 0; i < outChoices.Count; i++)
                    {
                        OutBox.AddItem(outChoices[i].Label);
                        _asioOutChanIds.Add(outChoices[i].Id);
                        if (outChoices[i].Id == app.Eng.ActiveAsioOutputChannel || (outSel == 0 && outChoices[i].Id == wantOutCh)) outSel = i;
                    }
                    OutBox.Disabled = outChoices.Count == 0;
                    if (outChoices.Count > 0) OutBox.Select(outSel);
                }
                else
                {
                    string wantCh = Cfg.GetS("asio_in_ch", "0");
                    string label = int.TryParse(wantCh, out int idx) && idx >= 0 ? (idx + 1).ToString() : (string.IsNullOrWhiteSpace(wantCh) ? "—" : wantCh);
                    AsioChanBox.AddItem(label);
                    _asioChanIds.Add(wantCh);
                    AsioChanBox.Select(0);
                    AsioChanBox.Disabled = true;

                    string wantOutCh = Cfg.GetS("asio_out_ch", "0+1");
                    OutBox.AddItem(string.IsNullOrWhiteSpace(wantOutCh) ? "—" : wantOutCh);
                    _asioOutChanIds.Add(wantOutCh);
                    OutBox.Select(0);
                    OutBox.Disabled = true;
                }
            }
            finally { _filling = prevFilling; }
        }

        void FillDeviceFormat()
        {
            if (BufferBox == null || RateBox == null) return;
            bool prev = _filling;
            _filling = true;
            try
            {
                int wantBuf = Cfg.GetI(DeviceKey + "buf", 128);
                int bufIdx = Array.IndexOf(BufferSizes, wantBuf);
                if (bufIdx < 0) bufIdx = Array.IndexOf(BufferSizes, 128);
                BufferBox.Select(Math.Max(bufIdx, 0));

                int wantRate = Cfg.GetI(DeviceKey + "rate", 48000);
                int rateIdx = Array.IndexOf(SampleRates, wantRate);
                if (rateIdx < 0) rateIdx = Array.IndexOf(SampleRates, 48000);
                RateBox.Select(Math.Max(rateIdx, 0));
            }
            finally { _filling = prev; }
            if (_deviceFormatRow != null) _deviceFormatRow.Visible = HasDeviceFormat;
        }

        public void FillDevices()
        {
            _filling = true;
            try
            {
                if (DriverBox != null)
                {
                    string wantMode = Cfg.GetS("audio_driver", AudioEngine.DriverDefault);
                    bool useAlt = (AsioSession.IsSupported && wantMode == AudioEngine.DriverAsio) ||
                                  (CoreAudioSession.IsSupported && wantMode == AudioEngine.DriverCoreAudio) ||
                                  (JackSession.IsSupported && wantMode == AudioEngine.DriverJack);
                    DriverBox.Select(useAlt ? 1 : 0);
                    _lastMode = SelectedDriverMode;
                }
                FillInputDevices();
                FillOutputDevices();
                FillDeviceFormat();
            }
            finally { _filling = false; }
            RefreshAsioChannels();
        }

        public static void ApplyFps()
        {
            int i = Cfg.GetI("fps", 0);
            Engine.MaxFps = new[] { 0, 60, 120, 144, 240 }[Math.Clamp(i, 0, 4)];
            DisplayServer.WindowSetVsyncMode(i == 4 ? DisplayServer.VSyncMode.Disabled : DisplayServer.VSyncMode.Enabled);
        }

        void FillGuitarTuning()
        {
            if (_guitarTuning == null) return;
            _fillingTuning = true;
            try
            {
                _guitarTuning.Clear();
                _guitarTunings.Clear();
                var cur = app.Audio.GuitarTuning();
                int sel = -1;
                foreach (var t in Chords.KnownTunings)
                {
                    if (t.midis.SequenceEqual(cur)) sel = _guitarTunings.Count;
                    _guitarTunings.Add(t.midis);
                    _guitarTuning.AddItem(Chords.TuningLabel(t.midis));
                }
                if (sel < 0 && cur.Count == 6)
                {
                    sel = _guitarTunings.Count;
                    _guitarTunings.Add(cur.ToArray());
                    _guitarTuning.AddItem(Chords.TuningLabel(cur));
                }
                _guitarTuning.Select(Math.Max(sel, 0));
            }
            finally { _fillingTuning = false; }
        }

        public override void OnOpen() { FillDevices(); FillGuitarTuning(); }

        public override void Tick(double now, int frame)
        {
            if (!Visible) return;
            if (frame % 2 == 0)
            {
                if (app.Eng.Running)
                {
                    var x = app.Eng.SnapshotWindow("in", 1024);
                    double sq = 0; foreach (var v in x) sq += v * v;
                    GateMeter.Level = GameJudge.DbLevel(Math.Sqrt(sq / Math.Max(x.Length, 1)));
                }
                GateMeter.Gate = GameJudge.DbLevel(app.Judge.Gate());
                GateMeter.QueueRedraw();
            }
            if (frame % 20 == 0)
            {
                string status = !app.Eng.Running ? "audio off" : app.Eng.Connecting ? "Starting audio…" :
                    app.Eng.WrongInput ? "Could not open the audio input." :
                    app.Eng.LastSignal > 0 && now - app.Eng.LastSignal < 4 ? "signal OK" : "no input signal";
                double outMs = app.Eng.MonitorOutputLatency() * 1000.0;
                double inMs = app.Eng.DuplexInputLatency() * 1000.0;
                Status.Text = app.Eng.UsingAsio && app.Eng.AsioHasOutput
                    ? I18n.F("ASIO (%d buf) · Latency ≈ %.1f ms (in %.1f + out %.1f) · %s · %.0f fps (at %d Hz)",
                        app.Eng.AsioBufferSize, inMs + outMs, inMs, outMs, I18n.T(status), Engine.GetFramesPerSecond(), (int)app.Eng.MixRate())
                    : app.Eng.UsingAsio
                        ? I18n.F("ASIO (%d buf) · Output latency ≈ %.0f ms · %s · %.0f fps (at %d Hz sample rate)",
                            app.Eng.AsioBufferSize, outMs, I18n.T(status), Engine.GetFramesPerSecond(), (int)app.Eng.MixRate())
                        : app.Eng.UsingCoreAudio && app.Eng.DuplexHasOutput
                            ? I18n.F("CoreAudio (%d buf) · Latency ≈ %.1f ms (in %.1f + out %.1f) · %s · %.0f fps (at %d Hz)",
                                app.Eng.CoreAudioBufferSize, inMs + outMs, inMs, outMs, I18n.T(status), Engine.GetFramesPerSecond(), (int)app.Eng.MixRate())
                            : app.Eng.UsingCoreAudio
                                ? I18n.F("CoreAudio (%d buf) · Output latency ≈ %.0f ms · %s · %.0f fps (at %d Hz sample rate)",
                                    app.Eng.CoreAudioBufferSize, outMs, I18n.T(status), Engine.GetFramesPerSecond(), (int)app.Eng.MixRate())
                        : app.Eng.UsingJack && app.Eng.DuplexHasOutput
                            ? I18n.F("JACK (%d buf) · Latency ≈ %.1f ms (in %.1f + out %.1f) · %s · %.0f fps (at %d Hz)",
                                app.Eng.JackBufferSize, inMs + outMs, inMs, outMs, I18n.T(status), Engine.GetFramesPerSecond(), (int)app.Eng.MixRate())
                            : app.Eng.UsingJack
                                ? I18n.F("JACK (%d buf) · Output latency ≈ %.0f ms · %s · %.0f fps (at %d Hz sample rate)",
                                    app.Eng.JackBufferSize, outMs, I18n.T(status), Engine.GetFramesPerSecond(), (int)app.Eng.MixRate())
                                : I18n.F("Output latency ≈ %.0f ms · %s · %.0f fps (at %d Hz sample rate)", outMs,
                                    I18n.T(status), Engine.GetFramesPerSecond(), (int)app.Eng.MixRate());
            }
        }
    }
}
