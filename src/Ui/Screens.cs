using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Godot;

namespace GuitarProGamer
{
    // ==================================================================== main menu
    public partial class MenuView : Control
    {
        public event Action<string> Action;
        readonly Main app;
        readonly List<Button> _items = new();
        readonly Label _hint, _levelLbl, _xpLbl, _stats, _eyebrow, _title, _secondLine, _detail;
        readonly Button _primary, _signal;
        readonly ProgressBar _levelBar;
        double _hintT;
        bool resume;
        readonly Action _resizeHero;

        public MenuView(Main main)
        {
            app = main;
            SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            AddChild(Stage.Backdrop());
            var col = UiSkin.Col(12);
            col.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            col.AnchorLeft = .049f; col.AnchorRight = .951f; col.AnchorTop = .044f; col.AnchorBottom = .969f;
            AddChild(col);

            Button Item(string text, string icon, string act)
            {
                var b = UiSkin.Btn(I18n.T(text), () => Action?.Invoke(act == "start" ? (resume ? "continue" : "lesson") : act), icon);
                b.FocusMode = FocusModeEnum.All;
                b.MouseDefaultCursorShape = CursorShape.PointingHand;
                Tween motion = null;
                void Highlight()
                {
                    if (!b.IsVisibleInTree()) return;
                    b.PivotOffset = b.Size * .5f;
                    motion?.Kill();
                    var scale = b.IsHovered() ? 1.035f : 1;
                    motion = b.CreateTween();
                    motion.TweenProperty(b, "scale", Vector2.One * scale, .12).SetTrans(Tween.TransitionType.Quad);
                }
                b.MouseEntered += Highlight;
                b.MouseExited += Highlight;
                b.SetMeta("act", act);
                _items.Add(b);
                return b;
            }
            _primary = Item("", "play", "start");
            var library = Item("Library", "record", "library");
            _signal = Item("", "signal", "settings");

            var brand = UiSkin.Row(Stage.Mark(53), Stage.Heading("Guitar Pro", 34), Stage.Heading("Gamer", 34, Stage.Flame));
            brand.AddThemeConstantOverride("separation", 6);
            _levelLbl = Stage.Heading("", 21, Stage.Gold);
            _xpLbl = UiSkin.Lbl("", 14, Stage.Paper);
            _levelBar = new ProgressBar { ShowPercentage = false, CustomMinimumSize = new Vector2(188, 6) };
            _levelBar.AddThemeStyleboxOverride("background", UiSkin.Box(Stage.Rule, null, 0, 0, Vector4.Zero));
            _levelBar.AddThemeStyleboxOverride("fill", UiSkin.Box(Stage.Gold, null, 0, 0, Vector4.Zero));
            _signal.AddThemeStyleboxOverride("normal", UiSkin.Box(new Color("#0a111cf5"), Stage.Rule, 3));
            _signal.AddThemeConstantOverride("h_separation", 9);
            _signal.CustomMinimumSize = new Vector2(180, 38);
            _signal.SizeFlagsVertical = SizeFlags.ShrinkCenter;
            col.AddChild(UiSkin.Row(brand, UiSkin.Spacer(false, 26), _signal, UiSkin.Spacer(),
                Stage.Group(UiSkin.Col(3, UiSkin.Row(_levelLbl, UiSkin.Spacer(), _xpLbl), _levelBar), new Vector4(16, 8, 16, 10))));

            Control Space() => new Control { SizeFlagsVertical = SizeFlags.ExpandFill };
            col.AddChild(Space());
            _eyebrow = Stage.Heading("", 23, Stage.Mint);
            var stripes = Stage.Heading("///", 23, Stage.Flame);
            _title = Stage.Heading("", 86);
            _title.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            _title.MaxLinesVisible = 2;
            _title.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            _secondLine = Stage.Heading("", 80, Stage.Flame);
            var headline = UiSkin.Col(-22, _title, _secondLine);
            _title.AddThemeColorOverride("font_shadow_color", new Color("#03070fcc"));
            _title.AddThemeConstantOverride("shadow_offset_y", 5);
            _detail = UiSkin.Lbl("", 19, new Color("#d7dde3"));
            _detail.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            _primary.CustomMinimumSize = new Vector2(228, 62);
            library.CustomMinimumSize = new Vector2(188, 62);
            Stage.ActionStyle(_primary, 26);
            Stage.ActionStyle(library, 26, false);
            var actions = UiSkin.Row(_primary, library);
            actions.AddThemeConstantOverride("separation", 18);
            _stats = UiSkin.Lbl("", 14, Stage.Gold);
            _stats.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            var hero = UiSkin.Col(10, UiSkin.Row(stripes, _eyebrow), headline, _detail, new Control(), actions, _stats);
            hero.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;
            col.AddChild(hero);
            void ResizeHero()
            {
                float width = Math.Clamp(Size.X * .39f, 465, 600);
                hero.CustomMinimumSize = new Vector2(width, 0);
                int fontSize = (int)(width * .158f);
                _title.AddThemeFontSizeOverride("font_size", resume ? (int)(width * .118f) : fontSize);
                _secondLine.AddThemeFontSizeOverride("font_size", fontSize);
                headline.AddThemeConstantOverride("separation", -fontSize / 4);
            }
            Resized += ResizeHero;
            _resizeHero = ResizeHero;
            ResizeHero();
            col.AddChild(Space());

            var dock = UiSkin.Row();
            dock.AddThemeConstantOverride("separation", 3);
            foreach (var b in new[] { Item("Free play", "signal", "free"), Item("Tuner", "tuner", "tuner"), Item("Chord trainer", "trainer", "trainer"),
                Item("Amp", "amp", "amp"), Item("Song options", "sliders", "opts"), Item("Settings", "gear", "settings"), Item("Quit", "power", "quit") })
            {
                b.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                b.CustomMinimumSize = new Vector2(0, 72);
                b.Text = b.Text.ToUpperInvariant();
                b.AddThemeFontOverride("font", Stage.Display);
                b.AddThemeFontSizeOverride("font_size", 20);
                b.AddThemeConstantOverride("h_separation", 10);
                b.AddThemeConstantOverride("icon_max_width", 24);
                var tile = UiSkin.Box(new Color("#101a28f7"), Stage.Rule, 2);
                tile.BorderWidthTop = 3;
                b.AddThemeStyleboxOverride("normal", tile);
                b.AddThemeStyleboxOverride("hover", UiSkin.Box(Stage.Field, Stage.Mint, 2));
                dock.AddChild(b);
            }
            col.AddChild(dock);
            _hint = UiSkin.Lbl("", 13, Stage.Muted);
            _hint.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            var guitar = UiSkin.Lbl(I18n.T("With the guitar:  1st string ↑      6th string ↓      strum all the strings = select"), 13, Stage.Muted);
            col.AddChild(Stage.Group(UiSkin.Row(_hint, guitar), new Vector4(10, 5, 10, 5)));
            guitar.Visible = Cfg.GetB("guitar_nav", true);
            VisibilityChanged += () => guitar.Visible = Cfg.GetB("guitar_nav", true);
            app.Ready += () => app.Dialogs.Settings.Closed += () => guitar.Visible = Cfg.GetB("guitar_nav", true);
            // Up/down follows the same sequence as guitar navigation, including the horizontal dock.
            for (int i = 0; i < _items.Count; i++)
            {
                _items[i].FocusNeighborBottom = _items[i].GetPathTo(_items[(i + 1) % _items.Count]);
                _items[i].FocusNeighborTop = _items[i].GetPathTo(_items[(i + _items.Count - 1) % _items.Count]);
            }
            SetHint();
        }

        void SetHint()
        {
            _hint.Text = I18n.T("↑ ↓  Move      Enter  Select      F11  Fullscreen");
            _hint.AddThemeColorOverride("font_color", Stage.Muted);
        }

        public override void _Process(double dt)
        {
            if (!IsVisibleInTree()) return;
            bool signal = app.Eng.Running && app.Eng.InPeak > 0.002;
            _signal.Text = I18n.T(!app.Eng.Running ? "Audio off" : signal ? "Input detected" : "Check input");
            _signal.Modulate = signal ? Stage.Mint : Colors.White;
            if (_hintT > 0 && (_hintT -= dt) <= 0) SetHint();
        }

        /// <summary>Menu driven by the guitar: 1st string = up, 6th string = down, strum = select.</summary>
        public void GuitarMove(GuitarNav.Move m)
        {
            if (!Visible) return;
            var vis = _items.Where(b => b.Visible).ToList();
            int i = vis.FindIndex(b => b.HasFocus());
            if (m == GuitarNav.Move.Enter)
            {
                if (i < 0) return;
                // a stray strum must not close the game: Quit is only for the keyboard and the mouse
                if (vis[i].GetMeta("act").AsString() == "quit") { Flash(I18n.T("To quit, press Enter or click.")); return; }
                Flash(I18n.T("♪ Strum: select"));
                vis[i].EmitSignal(BaseButton.SignalName.Pressed);
                return;
            }
            int n = vis.Count;
            int j = i < 0 ? 0 : (i + (m == GuitarNav.Move.Next ? 1 : -1) + n) % n;
            vis[j].GrabFocus();
            Flash(m == GuitarNav.Move.Next ? I18n.T("♪ 6th string: down") : I18n.T("♪ 1st string: up"));
        }

        void Flash(string t) { _hint.Text = t; _hint.AddThemeColorOverride("font_color", Stage.Gold); _hintT = 1.2; }

        public void Refresh()
        {
            var p = app.Player;
            resume = app.Song != null && p.Track != null && !p.Finished &&
                (Cfg.GetStrList("recent_songs").Contains(SongCatalog.KeyFor(app.Song.Path)) || p.Pos > p.Track.Measures[0].Start);
            _eyebrow.Text = I18n.T(resume ? "LAST SESSION" : "FIRST LESSON");
            var lesson = I18n.T("Play your\nfirst note").Split('\n');
            _title.Uppercase = !resume;
            _title.Text = resume ? app.Song.Title : lesson[0];
            _secondLine.Visible = !resume;
            _secondLine.Text = lesson.ElementAtOrDefault(1) ?? "";
            _title.TooltipText = resume ? _title.Text : "";
            _resizeHero();
            _detail.Text = resume ? I18n.F("Bar %d of %d", Math.Max(1, p.Track.Measures.FindLastIndex(m => m.Start <= p.Pos) + 1), p.Track.Measures.Count)
                + $"   ·   {app.SpeedPct:0} %   ·   " + I18n.T(new[] { "Listen", "Learn", "Challenge" }[app.Mode])
                : I18n.T("Start with open strings. The song waits for you.");
            _primary.Text = I18n.T(resume ? "Resume" : "Start lesson").ToUpperInvariant();
            var lv = Cfg.LevelOf(Cfg.Xp);
            _levelLbl.Text = I18n.F("LEVEL %d", lv.lvl);
            _levelBar.MaxValue = lv.hi - lv.lo; _levelBar.Value = Cfg.Xp - lv.lo;
            _xpLbl.Text = $"{Cfg.Xp:N0} XP";
            int plays = 0;
            var best = new Dictionary<string, int>();
            foreach (var kv in Cfg.Songs())
            {
                if (kv.Value is not JsonObject e || Cfg.EI(e, "plays") <= 0) continue;
                plays += Cfg.EI(e, "plays");
                string key = kv.Key.Split('#')[0];
                best[key] = Math.Max(best.GetValueOrDefault(key), Cfg.EI(e, "stars"));
            }
            _stats.Visible = plays > 0;
            _stats.Text = plays > 0 ? I18n.F("%d songs played · %d plays · %d stars earned", best.Count, plays, best.Values.Sum()) : "";
            SetHint();
            Modulate = new Color(1, 1, 1, .6f);
            CreateTween().TweenProperty(this, "modulate", Colors.White, .18);
            _primary.CallDeferred("grab_focus");
        }
    }

    // ==================================================================== results
    public partial class ResultView : Control
    {
        public event Action Retry, ChooseSong, GoMenu;
        public event Action<int, int> Review;
        readonly Label title, song, rank, breakdown, progress, advice;
        readonly Label[] stats = new Label[3], captions = new Label[3];
        readonly Button retry, review;
        readonly Control heat;
        readonly ProgressBar xp;
        Tween xpTween;
        RunSummary summary;
        int selFrom = -1, selTo = -1;   // marked bars (0-based); -1 = none
        int anchor = -1;                // bar where the mouse drag started

        public ResultView()
        {
            SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            Visible = false; MouseFilter = MouseFilterEnum.Stop;
            AddChild(Stage.Backdrop(.27f));
            var center = new CenterContainer();
            center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            center.AnchorRight = .61f;
            AddChild(center);
            var card = new PanelContainer { CustomMinimumSize = new Vector2(655, 0) };
            card.AddThemeStyleboxOverride("panel", Stage.Panel(new Vector4(30, 22, 30, 28)));
            center.AddChild(card);
            var col = UiSkin.Col(14); card.AddChild(col);
            title = Stage.Heading("", 45);
            rank = UiSkin.Lbl("", 34, Stage.Gold);
            col.AddChild(UiSkin.Row(Stage.Mark(45), title, UiSkin.Spacer(), rank));
            song = UiSkin.Lbl("", 16, Stage.Mint); song.ClipText = true;
            col.AddChild(song);
            var row = UiSkin.Row();
            for (int i = 0; i < 3; i++)
            {
                stats[i] = Stage.Heading("", 48, i == 0 ? Stage.Mint : Stage.Paper);
                captions[i] = Stage.Heading("", 18, Stage.Muted);
                var cell = Stage.Group(UiSkin.Col(-5, stats[i], captions[i]));
                cell.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                row.AddChild(cell);
            }
            col.AddChild(row);
            breakdown = UiSkin.Lbl("", 15, Stage.Paper); col.AddChild(breakdown);
            progress = Stage.Heading("", 22, Stage.Gold); col.AddChild(progress);
            xp = new ProgressBar { ShowPercentage = false, CustomMinimumSize = new Vector2(0, 8) }; col.AddChild(xp);
            xp.AddThemeStyleboxOverride("fill", UiSkin.Box(Stage.Gold, null, 2, 0, Vector4.Zero));
            advice = Stage.Heading("", 21);
            heat = new Control { CustomMinimumSize = new Vector2(0, 40), MouseDefaultCursorShape = CursorShape.PointingHand };
            heat.Draw += DrawHeat;
            // click marks one bar; click and drag marks a stretch
            int BarAt(float x) => Math.Clamp((int)(x / heat.Size.X * summary.Meas.Count), 0, summary.Meas.Count - 1);
            heat.GuiInput += e =>
            {
                if (summary == null || summary.Meas.Count == 0) return;
                if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left } m)
                {
                    if (m.Pressed) SelectBars(anchor = BarAt(m.Position.X), anchor);
                    else anchor = -1;
                }
                else if (e is InputEventMouseMotion mm && anchor >= 0 && (mm.ButtonMask & MouseButtonMask.Left) != 0)
                    SelectBars(anchor, BarAt(mm.Position.X));
            };
            col.AddChild(Stage.Group(UiSkin.Col(6, advice, heat)));
            Button ActionButton(string name, Action act)
            {
                var b = UiSkin.Btn(I18n.T(name), act);
                b.FocusMode = FocusModeEnum.All; b.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                b.CustomMinimumSize = new Vector2(0, 44);
                return b;
            }
            review = ActionButton("Review", () => { var (a, b) = ReviewRange(); Review?.Invoke(a, b); });
            Stage.ActionStyle(review, 24);
            review.Icon = UiSkin.Icon("play");
            col.AddChild(review);
            retry = ActionButton("↻ Retry", () => Retry?.Invoke());
            col.AddChild(UiSkin.Row(retry, ActionButton("Songs", () => ChooseSong?.Invoke()), ActionButton("Menu", () => GoMenu?.Invoke())));
        }

        public void ShowSummary(RunSummary d)
        {
            summary = d; Show();
            title.Text = I18n.T(d.Practice ? "Practice complete" : "SONG COMPLETE!");
            song.Text = $"{d.Title}  ·  {d.Artist}  ·  {d.Track}";
            rank.Text = d.Practice ? "" : UiSkin.Stars(d.Stars);
            string[] names = d.Learning ? new[] { "Completed", "First try", "Skipped" } : new[] { "ACCURACY", "SCORE", "MAX COMBO" };
            string[] values = d.Learning ? new[] { $"{d.Completed}/{d.Total}", $"{d.FirstTry}", $"{d.Total - d.Completed}" } :
                new[] { $"{d.Acc:0} %", $"{d.Score:N0}", $"{d.MaxCombo}" };
            for (int i = 0; i < 3; i++) { captions[i].Text = I18n.T(names[i]); stats[i].Text = values[i]; }
            var c = d.Counts;
            breakdown.Visible = !d.Learning;
            breakdown.Text = I18n.F("%d perfect · %d good · %d ok · %d missed", c["perfect"], c["good"], c["ok"], c["wrong"] + c["miss"]);
            progress.Text = (d.Record ? I18n.T("NEW RECORD!") + "   " : "") +
                I18n.F(d.LevelUp > 0 ? "LEVEL UP: %d!  +%d XP" : "Level %d · +%d XP", d.Lvl, d.Score);
            xp.MaxValue = Math.Max(1, d.LvlHi - d.LvlLo); xp.Value = Math.Clamp(d.XpBefore - d.LvlLo, 0, xp.MaxValue);
            xpTween?.Kill();
            xpTween = CreateTween();
            xpTween.TweenProperty(xp, "value", d.XpAfter - d.LvlLo, .5).SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
            int worst = d.Meas.FindIndex(m => m.pct >= 0);
            for (int i = 0; i < d.Meas.Count; i++)
                if (d.Meas[i].pct >= 0 && d.Meas[i].pct < d.Meas[worst].pct) worst = i;
            anchor = -1;
            int pick = worst >= 0 && d.Meas[worst].pct < 80 ? worst : -1;
            SelectBars(pick, pick);
            (review.Visible ? review : retry).GrabFocus();
        }

        void SelectBars(int a, int b)
        {
            selFrom = Math.Min(a, b); selTo = Math.Max(a, b); review.Visible = selFrom >= 0;
            advice.Text = selFrom < 0 ? I18n.T("No weak bars: great job!")
                : selFrom == selTo ? I18n.F("Review bar %d", selFrom + 1) : I18n.F("Review bars %d–%d", selFrom + 1, selTo + 1);
            if (selFrom >= 0)
            {
                var (from, to) = ReviewRange();
                review.Text = I18n.F("Practice bars %d–%d", from, to).ToUpperInvariant();
            }
            heat.QueueRedraw();
        }

        /// <summary>Bar numbers to loop. A single bar gets its neighbours as context; a dragged stretch is kept exactly.</summary>
        (int from, int to) ReviewRange() => selFrom == selTo
            ? (Math.Max(1, selFrom), Math.Min(summary.Meas.Count, selFrom + 2))
            : (selFrom + 1, selTo + 1);

        void DrawHeat()
        {
            if (summary == null || summary.Meas.Count == 0) return;
            float w = heat.Size.X / summary.Meas.Count;
            for (int i = 0; i < summary.Meas.Count; i++)
            {
                int p = summary.Meas[i].pct;
                float h = p < 0 ? 4 : 9 + p * 0.25f;
                Color ink = p < 0 ? Stage.Rule : p < 70 ? UiSkin.Red : p < 90 ? Stage.Gold : Stage.Mint;
                heat.DrawRect(new Rect2(i*w, 36-h, Math.Max(1, w-2), h), ink);
            }
            if (selFrom >= 0) heat.DrawRect(new Rect2(selFrom*w, 0, Math.Max(1, (selTo-selFrom+1)*w - 1), 40), Colors.White, false, 2);
        }
    }

    // ==================================================================== in-game song search
    public partial class SearchDialog : ModalWindow
    {
        public LibraryView Lib;
        public SearchDialog(Main a) : base(a, I18n.T("Search songs"), new Vector2(1110, 0))
        {
            Lib = new LibraryView(a, true) { CustomMinimumSize = new Vector2(1050, 572) };
            Lib.SetAnchorsAndOffsetsPreset(LayoutPreset.TopLeft);
            Lib.BackPressed += Close;
            Lib.OpenConverter += () => { Close(); app.Dialogs.Conv.Open(); };
            Lib.ManageLibrary += () => app.Dialogs.Manager.Open();
            Lib.PlaySong += (p, m, t) => { Close(); app.PlayFromLibrary(p, m, t); };
            Lib.TunerRequested += t => app.Dialogs.Tuner.OpenTuner(t);
            Lib.SongDeleted += app.Songs.OnSongDeleted;
            Lib.EditSong += p => { Close(); if (app.Songs.LoadSongFile(p) == "") app.Editor.OpenCurrent("game"); };
            Lib.NewSong += () => { Close(); app.Songs.AddNew(SongEdit.NewSong(I18n.T("New song"))); app.Editor.OpenCurrent("game"); };
            Body.AddChild(Lib);
            Lib.Visible = false;
        }

        public override void OnOpen() { Lib.Visible = true; Lib.FocusSearch(); }
    }
}
