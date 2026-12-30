using System.Linq;
using Godot;

namespace GuitarProGamer
{
    /// <summary>Free play: no song and no score. The 3D fretboard and a large readout show the note being played.</summary>
    public partial class FreePlayScreen : Control
    {
        readonly Main app;
        readonly Label _note, _position, _status;

        /// <summary>Standard or user tuning, ordered from string 1 (thinnest) like any other track.</summary>
        public STrack Track { get; private set; }
        public string NoteText => _note.Text;

        public FreePlayScreen(Main a)
        {
            app = a;
            SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            MouseFilter = MouseFilterEnum.Ignore;

            var title = UiSkin.Lbl(I18n.T("Free play"), 22, Colors.White);
            title.AddThemeFontOverride("font", UiSkin.TitleFont);
            title.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            var back = UiSkin.IconBtn("home", I18n.T("Main menu (Esc)"), () => app.ShowScreen("menu"));
            var tuner = UiSkin.IconBtn("tuner", I18n.T("Tuner"), () => app.Dialogs.Tuner.OpenTuner());
            var amp = UiSkin.Btn(I18n.T("Amp and sounds"), () => app.Dialogs.Amp.Open(), "amp");
            var settings = UiSkin.IconBtn("gear", I18n.T("Settings"), () => app.Dialogs.Settings.Open());
            foreach (var b in new[] { back, tuner, amp, settings }) b.FocusMode = FocusModeEnum.All;
            var head = UiSkin.Row(back, title, amp, tuner, settings);
            head.SetAnchorsAndOffsetsPreset(LayoutPreset.TopWide);
            head.OffsetLeft = 24; head.OffsetRight = -24; head.OffsetTop = 16;
            AddChild(head);

            _note = UiSkin.Lbl("", 110, Colors.White, HorizontalAlignment.Center);
            _note.AddThemeFontOverride("font", UiSkin.TitleFont);
            _position = UiSkin.Lbl("", 22, UiSkin.Cyan, HorizontalAlignment.Center);
            _status = UiSkin.Lbl("", 15, UiSkin.Dim, HorizontalAlignment.Center);
            var readout = UiSkin.Col(0, _note, _position, _status);
            readout.SetAnchorsAndOffsetsPreset(LayoutPreset.TopWide);
            readout.OffsetTop = 80;
            readout.MouseFilter = MouseFilterEnum.Ignore;
            AddChild(readout);
        }

        public void Open()
        {
            var saved = Cfg.GetIntList("guitar_tuning");     // saved from the lowest string up
            Track = new STrack { Tuning = saved.Count == 6 ? saved.AsEnumerable().Reverse().ToList() : Chords.GuitarStd.ToList() };
            Refresh();
        }

        public void Refresh()
        {
            var live = app.Live.State;
            bool heard = live.Active && !live.IsChord && live.Midi > 0;
            _note.Text = heard ? Chords.MidiName(live.Midi) : "—";
            _note.Modulate = new Color(1, 1, 1, heard ? live.Alpha : .35f);
            _position.Text = heard && live.Markers.Count > 0
                ? I18n.F("String %d · fret %d", live.Markers[0].String, live.Markers[0].Fret) + "   ·   " + I18n.Sprintf("%+.0f cents", live.Cents)
                : "";
            _status.Text = I18n.T(!app.Eng.Running ? "Audio off" : heard ? "Signal" : "Play any note");
        }
    }
}
