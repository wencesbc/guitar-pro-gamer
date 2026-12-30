using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace GuitarProGamer
{
    /// <summary>The 3D note highway (Rocksmith-style): notes travel along a fretboard towards a hit plane.
    /// X = fret, Y = string, Z = time. The camera glides along the neck following the notes about to come.</summary>
    public partial class Highway3D : Node3D
    {
        public SongPlayer Player; public GameSession Sess; public AudioEngine Engine;
        public LiveState Live;
        public bool Arrows = true, Strum = true, ShowChords = true, Fingers = true, ThickTop = true;
        public string Colors = "a";
        public double Zoom = 1.0;
        double _impactTime = -10;
        bool _failed;

        internal static Color ComboColor(int combo) => GameSession.Multiplier(combo) switch
        {
            1 => UiSkin.Accent, 2 => new Color("#be8bff"), 3 => new Color("#ff60a4"), _ => UiSkin.Gold
        };

        // --- geometry (world units)
        const double FW = 1.15;                 // width of a fret
        const double YTop = 1.2, YStep = 0.24; // top string height / spacing (thin strings: the neck is a narrow band at the bottom)
        const double NeckFrets = 7.7;           // the neck is drawn this many frets to each side of the camera: the whole width of the screen
        const double MidY = 0.6;
        double NeckHalf => NeckFrets * FW;
        static double Sm(double x) { x = Math.Clamp(x, 0.0, 1.0); return x * x * (3 - 2 * x); }
        const double Far = 27.0;                // far visible distance
        const double ZPerBeat = 5.2;
        const int MaxFret = 24;
        public double Zk => ZPerBeat / SongModel.TPQ * Zoom;      // world units per tick
        public double HorizonTicks => Far / Zk;

        Camera3D _cam;
        public double CamCenter = 4.0, CamSpan = 7.0;
        MeshInstance3D _backdrop; ShaderMaterial _backMat;
        readonly List<MeshInstance3D> _wires = new(); readonly List<Label3D> _fretLabels = new();
        readonly float[] _lit = new float[MaxFret + 2];
        InstrumentModel _instrument;
        (string palette, bool thickTop, int count) _style;
        readonly List<MeshInstance3D> _stringBars = new(); readonly List<ShaderMaterial> _stringMats = new();
        readonly List<MeshInstance3D> _glowLines = new(); readonly List<ShaderMaterial> _glowMats = new();
        readonly Dictionary<int, (double t, Color c)> _glow = new();
        readonly List<GemSlot> _gems = new(); readonly List<EventSlot> _evs = new();
        readonly List<BeatSlot> _beats = new();
        readonly List<RingSlot> _rings = new(); int _ringNext;
        readonly List<LiveSlot> _liveSlots = new();
        static readonly string[] LiveFretText = Enumerable.Range(0, MaxFret + 1).Select(i => i.ToString()).ToArray();
        readonly List<CpuParticles3D> _bursts = new(); int _burstNext;
        readonly List<CpuParticles3D> _smallBursts = new(); int _smallBurstNext;
        readonly HashSet<int> _used = new();
        SphereMesh _burstMesh;
        StandardMaterial3D _burstMat;
        Gradient _burstRamp;
        QuadMesh _ringQuad;
        bool _fxWarmed;
        static readonly string[] FretText = Enumerable.Range(0, MaxFret + 1).Select(i => i.ToString()).ToArray();
        static readonly string[] TieFretText = Enumerable.Range(0, MaxFret + 1).Select(i => $"({i})").ToArray();
        static readonly string[] FingerText = { "0", "1", "2", "3", "4", "5" };
        CpuParticles3D _ambient;
        Font _numFont, _textFont;
        public int StringCount = 6; bool _camReady;
        double _lastNow;

        class GemSlot { public Node3D Root; public MeshInstance3D Body, Sustain; public ShaderMaterial BodyMat, SusMat; public Label3D Num, Finger, Bend, Marks; }
        class EventSlot { public Node3D Root; public Label3D Chord, Stroke, Move; }
        class BeatSlot { public Node3D Root; public ShaderMaterial Mat; }
        class RingSlot { public MeshInstance3D M; public ShaderMaterial Mat; public double T0 = -10, Dur = 0.5; }
        class LiveSlot { public Node3D Root; public MeshInstance3D Frame, Halo; public ShaderMaterial FrameMat, HaloMat; public Label3D Num; }

        static Shader Sh(string n) => GD.Load<Shader>($"res://shaders/{n}.gdshader");
        static ShaderMaterial Mat(string n)
        {
            var m = new ShaderMaterial { Shader = Sh(n) };
            return m;
        }
        static QuadMesh Quad(float w = 1, float h = 1) => new() { Size = new Vector2(w, h) };

        // ---------------------------------------------------------------- geometry helpers
        static double OpenX(double center, double halfWidth, bool solo) => solo
            ? Math.Clamp(center, 2, MaxFret * FW + .3 - 2)
            : Math.Max(0, center - halfWidth);

        public double FretX(double fret) => (fret - 0.5) * FW;
        double RowY(int s, int n)
        {
            double step = n <= 1 ? YStep : Math.Min(YStep * 1.25, YStep * 5.0 / (n - 1));
            int row = ThickTop ? (n - s) : (s - 1);
            double top = YTop - (5 - (n - 1)) * 0.0;
            return top - row * step;
        }
        Color StrCol(int s) => Chords.StringColors[Colors].TryGetValue(s, out var c) ? c : new Color("#9a9a9a");

        public override void _Ready()
        {
            _numFont = new SystemFont { FontNames = new[] { "Inter", "Noto Sans", "DejaVu Sans" }, FontWeight = 800 };
            _textFont = new SystemFont { FontNames = new[] { "Inter", "Noto Sans", "DejaVu Sans" }, FontWeight = 700 };
            BuildEnvironment();
            BuildStatic();
        }

        void BuildEnvironment()
        {
            var env = new Godot.Environment
            {
                BackgroundMode = Godot.Environment.BGMode.Color, BackgroundColor = new Color("#04060e"),
                AmbientLightSource = Godot.Environment.AmbientSource.Color, AmbientLightColor = Colors_White(0.5f),
            };
            AddChild(new WorldEnvironment { Environment = env });
            _cam = new Camera3D { Fov = 56, Near = 0.1f, Far = 200f, Current = true };
            AddChild(_cam);
            _backdrop = new MeshInstance3D { Mesh = Quad(280, 120), Position = new Vector3(0, 20, -80) };
            _backMat = Mat("backdrop");
            _backdrop.MaterialOverride = _backMat;
            AddChild(_backdrop);
        }

        static Color Colors_White(float a) => new(a, a, a);

        void BuildStatic()
        {
            // fret wires on the hit plane + numbers under them, with metal fret wires
            for (int f = 0; f <= MaxFret; f++)
            {
                var w = new MeshInstance3D { Mesh = InstrumentModel.Wire(.036f, 1.52f), Position = new Vector3((float)(f * FW), (float)MidY, 0) };
                var m = Mat("instrument_wire"); m.RenderPriority = 3;
                m.SetShaderParameter("color", new Color(0.35f, 0.9f, 1f, 0.9f)); m.SetShaderParameter("intensity", 1.1f);
                w.MaterialOverride = m; AddChild(w); _wires.Add(w);
                if (f >= 1)
                {
                    bool dot = f is 3 or 5 or 7 or 9 or 12 or 15 or 17 or 19 or 21 or 24;
                    var lbl = new Label3D
                    {
                        Text = f.ToString(), Font = _numFont, FontSize = 96, PixelSize = 0.0078f, Modulate = dot ? new Color("#ffcf4a") : new Color("#ff9d2e"),
                        OutlineSize = 14, OutlineModulate = new Color(0, 0, 0, 0.8f), Shaded = false, DoubleSided = true,
                        Position = new Vector3((float)FretX(f), -0.62f, 0.15f), NoDepthTest = true, FixedSize = false
                    };
                    AddChild(lbl); _fretLabels.Add(lbl);
                }
            }
            _instrument = new InstrumentModel(false);
            _instrument.Root.Position = new(0,(float)MidY,0);
            AddChild(_instrument.Root);
            var board = InstrumentModel.Board((float)(MaxFret*FW+.3), (float)FW);
            board.Position += Vector3.Up*(float)MidY;
            AddChild(board);
            // strings (bars on the hit plane) and strum glow
            for (int s = 1; s <= 6; s++)
            {
                var bar = new MeshInstance3D { Mesh = InstrumentModel.Wire(.5f,1), RotationDegrees = new(0,0,90) };
                var bm = Mat("instrument_wire"); bm.RenderPriority = 4; bar.MaterialOverride = bm; AddChild(bar); _stringBars.Add(bar); _stringMats.Add(bm);
                var gl = new MeshInstance3D { Mesh = Quad() };
                var gm = Mat("fade_glow"); gm.RenderPriority = 5; gl.MaterialOverride = gm; gl.Visible = false; AddChild(gl); _glowLines.Add(gl); _glowMats.Add(gm);
            }
            // ambient floating sparks
            _ambient = new CpuParticles3D
            {
                Amount = 16, Lifetime = 9, Preprocess = 9, EmissionShape = CpuParticles3D.EmissionShapeEnum.Box, EmissionBoxExtents = new Vector3(16, 4, 16),
                Direction = Vector3.Up, Spread = 20, InitialVelocityMin = 0.15f, InitialVelocityMax = 0.5f, Gravity = Vector3.Zero, Position = new Vector3(0, 3, -12),
                Mesh = new SphereMesh { Radius = 0.05f, Height = 0.1f, RadialSegments = 6, Rings = 3 },
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, AlbedoColor = new Color(0.6f, 1f, 0.9f, 0.7f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha }
            };
            AddChild(_ambient);
            _burstRamp = new Gradient();
            _burstRamp.SetColor(0, new Color(1, 1, 1, 1)); _burstRamp.SetColor(1, new Color(1, 1, 1, 0));
            _burstMesh = new SphereMesh { Radius = 0.045f, Height = 0.09f, RadialSegments = 6, Rings = 3 };
            _burstMat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, BlendMode = BaseMaterial3D.BlendModeEnum.Add };
            _ringQuad = Quad(2.2f, 2.2f);
            for (int i = 0; i < 16; i++)
            {
                var p = NewBurst(16); AddChild(p); _bursts.Add(p);
            }
            for (int i = 0; i < 12; i++)
            {
                var p = NewBurst(8); AddChild(p); _smallBursts.Add(p);
            }
            for (int i = 0; i < 32; i++)
            {
                var m = Mat("ring"); m.RenderPriority = 9; var q = new MeshInstance3D { Mesh = _ringQuad, MaterialOverride = m, Visible = false };
                AddChild(q); _rings.Add(new RingSlot { M = q, Mat = m });
            }
            var liveQuad = Quad(1f, 1f);
            for (int i = 0; i < 6; i++)
            {
                var root = new Node3D { Visible = false };
                var fm = Mat("gem"); fm.RenderPriority = 7;
                fm.SetShaderParameter("fade_far", (float)Far);
                fm.SetShaderParameter("hollow", 0.92f);
                var frame = new MeshInstance3D { Mesh = liveQuad, MaterialOverride = fm };
                root.AddChild(frame);
                var hm = Mat("ring"); hm.RenderPriority = 5;
                hm.SetShaderParameter("progress", 0.42f);
                hm.SetShaderParameter("thickness", 0.36f);
                hm.SetShaderParameter("broken", false);
                var halo = new MeshInstance3D { Mesh = liveQuad, MaterialOverride = hm, Position = new Vector3(0, 0, -0.02f) };
                root.AddChild(halo);
                var num = new Label3D
                {
                    Font = _numFont, FontSize = 84, PixelSize = 0.0044f, OutlineSize = 14,
                    Shaded = false, DoubleSided = true, Position = new Vector3(0, 0.01f, 0.03f),
                    RenderPriority = 9, OutlineRenderPriority = 8
                };
                root.AddChild(num);
                AddChild(root);
                _liveSlots.Add(new LiveSlot { Root = root, Frame = frame, Halo = halo, FrameMat = fm, HaloMat = hm, Num = num });
            }
        }

        CpuParticles3D NewBurst(int amount) => new()
        {
            Emitting = false, OneShot = true, Explosiveness = 1f, Amount = amount, Lifetime = 0.7, Direction = new Vector3(0, 0.6f, 1), Spread = 80,
            InitialVelocityMin = 1.5f, InitialVelocityMax = 5.5f, Gravity = new Vector3(0, -5f, 0), ColorRamp = _burstRamp,
            Mesh = _burstMesh,
            MaterialOverride = _burstMat,
            ScaleAmountMin = 0.6f, ScaleAmountMax = 1.6f
        };

        // ---------------------------------------------------------------- pools
        GemSlot Gem(int i)
        {
            while (_gems.Count <= i)
            {
                var g = new GemSlot { Root = new Node3D() };
                g.BodyMat = Mat("gem"); g.BodyMat.RenderPriority = 6;   // above the strings and fret wires of the hit plane
                g.Body = new MeshInstance3D { Mesh = new QuadMesh { Size = new Vector2(1, 1) }, MaterialOverride = g.BodyMat };
                g.Root.AddChild(g.Body);
                g.SusMat = Mat("sustain");
                g.SusMat.RenderPriority = 4;
                g.SusMat.SetShaderParameter("fade_far", (float)Far);
                g.Sustain = new MeshInstance3D { Mesh = new PlaneMesh { Size = Vector2.One }, MaterialOverride = g.SusMat };
                g.Root.AddChild(g.Sustain);
                g.Num = new Label3D { Font = _numFont, FontSize = 90, PixelSize = 0.0042f, OutlineSize = 16, Shaded = false, DoubleSided = true, Position = new Vector3(0, 0, 0.02f), RenderPriority = 8, OutlineRenderPriority = 7 };
                g.Root.AddChild(g.Num);
                g.Finger = new Label3D { Font = _numFont, FontSize = 70, PixelSize = 0.0034f, OutlineSize = 10, Shaded = false, DoubleSided = true, Modulate = Colors_White(1), RenderPriority = 8, OutlineRenderPriority = 7 };
                g.Root.AddChild(g.Finger);
                g.Bend = new Label3D { Font = _numFont, FontSize = 90, PixelSize = 0.0046f, OutlineSize = 14, Shaded = false, DoubleSided = true, RenderPriority = 8, OutlineRenderPriority = 7 };
                g.Root.AddChild(g.Bend);
                g.Marks = new Label3D { Font = _textFont, FontSize = 70, PixelSize = 0.0038f, OutlineSize = 12, Shaded = false, DoubleSided = true, RenderPriority = 8, OutlineRenderPriority = 7 };
                g.Root.AddChild(g.Marks);
                AddChild(g.Root); _gems.Add(g);
            }
            return _gems[i];
        }

        EventSlot Ev(int i)
        {
            while (_evs.Count <= i)
            {
                var e = new EventSlot { Root = new Node3D() };
                e.Chord = new Label3D { Font = _textFont, FontSize = 90, PixelSize = 0.0052f, OutlineSize = 12, Shaded = false, DoubleSided = true, Modulate = UiSkin.Cyan };
                e.Stroke = new Label3D { Font = _textFont, FontSize = 70, PixelSize = 0.004f, OutlineSize = 8, Shaded = false, DoubleSided = true, Modulate = UiSkin.Stroke };
                e.Move = new Label3D { Font = _textFont, FontSize = 70, PixelSize = 0.0036f, OutlineSize = 8, Shaded = false, DoubleSided = true, Modulate = UiSkin.Cyan };
                e.Root.AddChild(e.Chord); e.Root.AddChild(e.Stroke); e.Root.AddChild(e.Move);
                AddChild(e.Root); _evs.Add(e);
            }
            return _evs[i];
        }

        BeatSlot Beat(int i)
        {
            while (_beats.Count <= i)
            {
                var mat = Mat("fade_glow");
                mat.SetShaderParameter("edge_soft", .32f);
                var b = new BeatSlot { Root = new MeshInstance3D { Mesh = Quad(), MaterialOverride = mat }, Mat = mat };
                AddChild(b.Root); _beats.Add(b);
            }
            return _beats[i];
        }

        // ---------------------------------------------------------------- per frame
        public override void _Process(double dt)
        {
            if (!Visible || _cam == null) return;
            var tr = Player?.Track;
            double now = Time.GetTicksMsec() / 1000.0;
            double lat = Engine != null ? Engine.OutputLatency() : 0.0;
            double pos = tr != null ? Player.VisualPos(lat) : 0.0;
            if (_drag && tr != null) pos = Player.Pos;
            int n = tr?.Tuning.Count ?? 6;
            StringCount = n;
            double zk = Zk;
            UpdateCamera(tr, pos, dt);
            double halfW = HalfW();
            double cx = FretX(CamCenter);
            if (!_fxWarmed) { _fxWarmed = true; WarmFx(cx, now); }
            if (tr != null) RunFx(tr, pos, n, now, cx, zk);
            int combo = Sess?.Combo ?? 0;
            double streak = Math.Clamp(combo / 30.0, 0.0, 1.0);
            float impact = (float)Math.Clamp(1 - (now - _impactTime) / .42, 0, 1);
            float surge = Sess?.Milestone is FxEvent milestone ? (float)Math.Clamp(1 - (now - milestone.T) / 1.2, 0, 1) : 0;
            // backdrop energy
            _backMat.SetShaderParameter("energy", (float)(0.25 + 0.75 * streak));
            _backMat.SetShaderParameter("pulse", _failed ? 0f : impact);
            _backMat.SetShaderParameter("miss", _failed ? impact : 0f);
            _backMat.SetShaderParameter("surge", _failed ? 0f : surge);
            _backMat.SetShaderParameter("accent", ComboColor(combo));
            _backdrop.Position = new Vector3((float)cx, 20, -80);
            const double nw = MaxFret * FW + .3, ncx = nw / 2;
            if (_style != (Colors, ThickTop, n))
            {
                _style = (Colors, ThickTop, n);
                for (int i = 0; i < 6; i++)
                {
                    int number = ThickTop ? n-i : i+1;
                    _instrument.SetString(i, StrCol(number), endY: (float)(RowY(number,n)-MidY), visible: i<n);
                }
            }
            // only the frets the next notes use are lit (wires and fret number)
            _used.Clear();
            if (tr != null)
            {
                int j0 = Player.FirstStillSounding(pos - 300); double lim = pos + 2600;
                for (int j = j0; j < tr.Events.Count && tr.Events[j].Tick <= lim; j++)
                    if (tr.Events[j].Tick + tr.Events[j].Dur >= pos - 300)
                        foreach (var nt in tr.Events[j].Notes) if (nt.Fret > 0) _used.Add(nt.Fret);
            }
            float ka = (float)(1.0 - Math.Exp(-dt * 9.0));
            for (int f = 0; f <= MaxFret + 1; f++) _lit[f] += ((_used.Contains(f) ? 1f : 0f) - _lit[f]) * ka;
            var gold = new Color(1f, 0.82f, 0.35f, 0.98f); var dimWire = new Color(.74f,.79f,.84f,.92f);
            for (int f = 0; f <= MaxFret; f++)
            {
                double x = f * FW;
                bool inWin = Math.Abs(x - cx) <= halfW + 0.02;
                float wl = Math.Max(_lit[f], _lit[f + 1]);
                var wm = (ShaderMaterial)_wires[f].MaterialOverride;
                _wires[f].Visible = f > 0 && Math.Abs(x-cx) < NeckHalf;
                wm.SetShaderParameter("color", inWin ? dimWire.Lerp(gold, wl) : new Color(dimWire, 0.75f));
                wm.SetShaderParameter("intensity", inWin ? 0.55f + 0.75f * wl : 0.45f);
            }
            for (int f = 1; f <= MaxFret; f++)
            {
                var l = _fretLabels[f - 1];
                bool inWin = Math.Abs(FretX(f) - cx) <= halfW;
                l.Visible = Math.Abs(FretX(f)-cx) < NeckHalf;
                var c0 = (f is 3 or 5 or 7 or 9 or 12 or 15 or 17 or 19 or 21 or 24) ? new Color("#ffcf4a") : new Color("#ff9d2e");
                l.Modulate = new Color(c0, inWin ? 0.65f + 0.35f * _lit[f] : 0.44f);
            }
            // strings
            for (int s = 1; s <= 6; s++)
            {
                bool active = s <= n;
                _stringBars[s - 1].Visible = active;
                if (!active) { _glowLines[s - 1].Visible = false; continue; }
                double y = RowY(s, n);
                var c = StrCol(s);
                double th = 0.035 + 0.075 * (double)s / 6.0;
                _stringBars[s - 1].Position = new Vector3((float)ncx, (float)y, 0.0f);
                _stringBars[s - 1].Scale = new Vector3((float)(th * .68), (float)nw, (float)(th * .68));
                _stringMats[s - 1].SetShaderParameter("color", new Color(c, 0.95f));
                _stringMats[s - 1].SetShaderParameter("intensity", (float)(1.0 + 0.4 * streak));
                var gl = _glowLines[s - 1];
                if (_glow.TryGetValue(s, out var g))
                {
                    double ga = Math.Clamp(1.0 - (now - g.t) / 0.45, 0.0, 1.0);
                    gl.Visible = ga > 0.0;
                    if (ga > 0.0)
                    {
                        gl.Position = new Vector3((float)ncx, (float)y, 0.03f);
                        gl.Scale = new Vector3((float)nw, (float)(0.14 + 0.3 * (1.0 - ga)), 1);
                        _glowMats[s - 1].SetShaderParameter("color", new Color(g.c, (float)ga));
                        _glowMats[s - 1].SetShaderParameter("intensity", 1.45f);
                        _glowMats[s - 1].SetShaderParameter("edge_soft", 0.5f);
                        _glowMats[s - 1].SetShaderParameter("fade_near", 100f); _glowMats[s - 1].SetShaderParameter("fade_far", 200f);
                    }
                }
                else gl.Visible = false;
            }
            if (tr == null) { HideFrom(0, 0, 0, 0); UpdateLiveMarkers(n, now, cx, halfW); return; }
            // ------------------------------------------------ beats and measures
            int bi = 0;
            foreach (var m in tr.Measures)
            {
                double mEnd = m.Start + m.Length;
                if (mEnd < pos - 400) continue;
                if (m.Start > pos + HorizonTicks) break;
                int bs = SongModel.TPQ * 4 / m.Den;
                for (int b = 0; b < m.Num; b++)
                {
                    double t = m.Start + b * bs;
                    double z = -(t - pos) * zk;
                    if (z > -1.5 || z < -Far) continue;
                    var beat = Beat(bi++);
                    beat.Root.Visible = true;
                    beat.Root.Position = new((float)cx, -.28f, (float)z);
                    beat.Root.Scale = new((float)(2 * halfW), .055f, 1);
                    // Fade out before reaching the strings. Only the downbeat is slightly stronger.
                    float opacity = (b == 0 ? .24f : .12f) * (float)Sm((-z - 1.5) / 2);
                    beat.Mat.SetShaderParameter("color", new Color(.75f, .79f, .84f, opacity));
                }
            }
            // ------------------------------------------------ notes
            double tHi = pos + HorizonTicks;
            int i0 = Player.FirstStillSounding(pos - 0.6 / zk);
            if (Player.Waiting) i0 = Math.Min(i0, Player.Ei);
            int gi = 0, ei = 0;
            double lastLabelZ = 1e9; string lastChord = "";
            var evs = tr.Events;
            for (int i = i0; i < evs.Count; i++)
            {
                var ev = evs[i];
                if (ev.Tick > tHi || (Player.HasLoop && ev.Tick >= Player.Loop.b)) break;
                if (Player.HasLoop && ev.Tick < Player.Loop.a) continue;
                double z = (pos - ev.Tick) * zk;
                Sess.Results.TryGetValue(i, out var res);
                string grade = res?.Grade;
                bool hit = grade != null && grade != "miss" && grade != "wrong";
                bool isWait = Player.Waiting && i == Player.Ei;
                double approach = 1.0 - Sm((-z / Far - 0.54) / 0.43);
                double alpha = approach;
                if (z > 0.05) alpha = Math.Clamp(1.0 - (z - 0.05) / 0.5, 0.0, 1.0);
                if ((z > 0.35 && res == null) || (hit && z > -0.05)) alpha = 0;
                if (hit && z > -6) alpha *= 0.35;
                if (grade == "miss") alpha *= 0.5;
                bool showHead = alpha > 0.01;
                // The end travels independently of the gem, even after a hit.
                // Clip the played portion at the strings, not at the moving gem.
                double dz = ev.Dur * zk;
                double nearZ = Math.Min(0, z - .18);
                double farZ = Math.Max(-Far, z - dz);
                bool slides = false;
                for (int ni = 0; ni < ev.Notes.Count; ni++)
                    if (ev.Notes[ni].SlideTo >= 0) { slides = true; break; }
                bool hasTail = dz > (slides ? .4 : 1.4) && nearZ > farZ && approach > .01;
                if (!showHead && !hasTail) continue;
                int pc = 0; int minS = 99, maxS = 0;
                double minF = 99, maxF = 0;
                foreach (var nt in ev.Notes)
                {
                    if (nt.Kind == NoteKind.Normal) { pc++; minS = Math.Min(minS, nt.String); maxS = Math.Max(maxS, nt.String); if (nt.Fret > 0) { minF = Math.Min(minF, nt.Fret); maxF = Math.Max(maxF, nt.Fret); } }
                }
                if (!showHead && pc != 1) continue;
                foreach (var nt in ev.Notes)
                {
                    if (!showHead && !nt.Playable) continue;
                    if (nt.Kind != NoteKind.Normal && nt.Kind != NoteKind.Tie && nt.Kind != NoteKind.Dead) continue;
                    double y = RowY(nt.String, n);
                    var c = StrCol(nt.String);
                    bool open = nt.Fret == 0 && nt.Kind != NoteKind.Dead;
                    bool openSolo = open && pc == 1;
                    double w = openSolo ? 2.85 : open ? .62 : FW * .91;
                    double x = open ? OpenX(cx, halfW, openSolo) : FretX(nt.Fret);
                    var g = Gem(gi++);
                    g.Root.Visible = true;
                    g.Root.Position = new Vector3((float)x, (float)y, (float)z);
                    g.Sustain.Visible = hasTail && pc == 1 && nt.Playable;
                    if (g.Sustain.Visible)
                    {
                        // a slide's tail runs diagonally to the fret it ends on
                        double dx = nt.SlideTo >= 0 && !open ? FretX(nt.SlideTo) - x : 0, len = nearZ - farZ;
                        g.Sustain.Rotation = new Vector3(0, (float)Math.Atan2(-dx, len), 0);
                        g.Sustain.Scale = new Vector3(open ? .16f : .29f, 1, (float)Math.Sqrt(dx * dx + len * len));
                        g.Sustain.Position = new Vector3((float)(dx / 2), 0, (float)((nearZ + farZ) / 2 - z));
                        var tint = grade == "miss" ? new Color("#6b7080") : c;
                        g.SusMat.SetShaderParameter("color", new Color(tint, (float)(.9 * approach)));
                    }
                    g.Body.Visible = showHead;
                    if (!showHead) { g.Num.Hide(); g.Finger.Hide(); g.Bend.Hide(); g.Marks.Hide(); continue; }
                    double near = Math.Clamp(1.0 + z / 3.5, 0.0, 1.0);
                    // Keep the fret number facing the player and offset perspective as it travels.
                    double distance = Math.Clamp(-z / Far, 0.0, 1.0);
                    double grow = (1.0 + 0.36 * near) * (1.0 + 0.5 * distance);
                    if (pc > 1) grow = 1.0;
                    else if (isWait) grow *= 1.0 + 0.035 * Math.Sin(now * 6.0);
                    double gh = pc > 1 ? .205 : open ? .50 : .50 + .18 * (1 - near);
                    g.Body.Scale = new Vector3((float)(w * grow), (float)(gh * grow), 1);
                    g.BodyMat.SetShaderParameter("aspect", (float)(w / gh));
                    var col = c;
                    if (grade == "miss") col = new Color("#6b7080");
                    if (nt.Kind == NoteKind.Dead) col = col.Lerp(new Color("#555a66"), 0.6f);
                    g.BodyMat.SetShaderParameter("color", col);
                    g.BodyMat.SetShaderParameter("alpha", (float)alpha);
                    g.BodyMat.SetShaderParameter("pop", (float)(res == null ? near : 0.0));
                    g.BodyMat.SetShaderParameter("fade_far", (float)Far);
                    g.BodyMat.SetShaderParameter("hollow", nt.Kind == NoteKind.Tie ? 1f : 0f);
                    g.BodyMat.SetShaderParameter("pending", isWait && Player.Holding && nt.Playable);
                    double pulse = isWait ? 1.15 + 0.25 * Math.Sin(now * 10.0) : 1.0;
                    g.BodyMat.SetShaderParameter("glow", (float)(pulse * (grade == "wrong" ? 1.4 : 1.0)));
                    // fret number
                    bool showNum = openSolo || Cfg.GetB("note_numbers", true);
                    g.Num.Visible = showNum && z > -Far * 0.8;
                    if (g.Num.Visible)
                    {
                        string numTxt = openSolo ? I18n.T("Open string") : nt.Kind == NoteKind.Dead ? "x" :
                            nt.Kind == NoteKind.Tie ? ((uint)nt.Fret < TieFretText.Length ? TieFretText[nt.Fret] : $"({nt.Fret})") :
                            ((uint)nt.Fret < FretText.Length ? FretText[nt.Fret] : nt.Fret.ToString());
                        if (g.Num.Text != numTxt) g.Num.Text = numTxt;
                        g.Num.Modulate = new Color(1, 1, 1, (float)alpha);
                        g.Num.OutlineModulate = new Color(0.02f, 0.03f, 0.08f, (float)(alpha * 0.9));
                        g.Num.Position = new Vector3(0, 0.01f, 0.04f);
                        double fontScale = pc > 1 ? .0028 * (1 + .3 * near)
                            : openSolo ? .0039 * grow : .0065 * (1 + .5 * distance + .04 * near);
                        g.Num.PixelSize = (float)(fontScale * (nt.Fret >= 10 ? .85 : 1));
                    }
                    g.Bend.Visible = nt.Bend > 0 && nt.Playable && z > -Far * 0.6;
                    if (g.Bend.Visible)
                    {
                        g.Bend.Text = (nt.Tech.HasFlag(Tech.PreBend) ? "●" : "") + BendLabel(nt.Bend) + (nt.Tech.HasFlag(Tech.Release) ? "↓" : "");
                        g.Bend.Modulate = new Color(UiSkin.Gold, (float)alpha);
                        g.Bend.OutlineModulate = new Color(0, 0, 0, (float)alpha);
                        // beside the gem in chords (rows are tight), above it for single notes
                        g.Bend.Position = pc > 1 ? new Vector3((float)(.5 * w + .14), 0, .05f) : new Vector3(0, (float)(.5 * gh * grow + .13), .05f);
                    }
                    string marks = Technique.Marks(nt);
                    g.Marks.Visible = marks != "" && z > -Far * 0.6;
                    if (g.Marks.Visible)
                    {
                        g.Marks.Text = marks;
                        g.Marks.Modulate = new Color(UiSkin.Cyan, (float)alpha);
                        g.Marks.OutlineModulate = new Color(0, 0, 0, (float)alpha);
                        // to the right of the gem; past the bend label in chords
                        g.Marks.HorizontalAlignment = HorizontalAlignment.Left;
                        g.Marks.Position = new Vector3((float)(.5 * w * grow + .06 + (pc > 1 && nt.Bend > 0 ? .34 : 0)), 0, .05f);
                    }
                    bool fing = pc == 1 && Fingers && nt.Finger > 0 && nt.Kind == NoteKind.Normal && !open && z > -Far * 0.5;
                    g.Finger.Visible = fing;
                    if (fing)
                    {
                        string fingTxt = (uint)nt.Finger < FingerText.Length ? FingerText[nt.Finger] : nt.Finger.ToString();
                        if (g.Finger.Text != fingTxt) g.Finger.Text = fingTxt;
                        g.Finger.Modulate = new Color(1f, 0.95f, 0.6f, (float)alpha);
                        g.Finger.OutlineModulate = new Color(0, 0, 0, (float)alpha);
                        g.Finger.Position = new Vector3((float)(-.5 * w * grow - .06), (float)(.43 * gh * grow), .05f);
                    }
                }
                if (!showHead) continue;
                // chord labels
                if (pc >= 2)
                {
                    var e = Ev(ei++);
                    e.Root.Visible = true;
                    double fx0 = minF < 99 ? minF : 1, fx1 = maxF > 0 ? maxF : 1;
                    bool anyOpen = false;
                    for (int ni = 0; ni < ev.Notes.Count; ni++)
                        if (ev.Notes[ni].Kind == NoteKind.Normal && ev.Notes[ni].Fret == 0) { anyOpen = true; break; }
                    double x0 = FretX(fx0) - FW * 0.55, x1 = FretX(fx1) + FW * 0.55;
                    if (anyOpen && minF >= 99) { x0 = cx - halfW * 0.5; x1 = cx + halfW * 0.5; }
                    double yTop = RowY(minS, n) + 0.33, yBot = RowY(maxS, n) - 0.33;
                    if (!ThickTop) { yTop = RowY(maxS, n) + 0.33; yBot = RowY(minS, n) - 0.33; }
                    double yy = Math.Max(yTop, yBot), y2 = Math.Min(yTop, yBot);
                    bool lbl = ShowChords && ev.Chord != "" && ev.Chord != lastChord && Math.Abs(z - lastLabelZ) > 1.5;
                    e.Chord.Visible = lbl;
                    if (lbl)
                    {
                        e.Chord.Text = ev.Chord;
                        e.Chord.Position = new Vector3((float)((x0 + x1) / 2), (float)(yy + 0.45), (float)z);
                        e.Chord.Modulate = new Color(UiSkin.Cyan, (float)alpha);
                        lastLabelZ = z; lastChord = ev.Chord;
                    }
                    bool st = Strum && ev.Stroke != "";
                    e.Stroke.Visible = st;
                    if (st)
                    {
                        e.Stroke.Text = ev.Stroke == "down" ? "▼" : "▲";
                        e.Stroke.Position = new Vector3((float)(x0 - 0.35), (float)((yy + y2) / 2), (float)z);
                        e.Stroke.Modulate = new Color(UiSkin.Stroke, (float)(alpha * (ev.StrokeAuto ? 0.55 : 1.0)));
                    }
                    e.Move.Visible = false;
                }
                // hand movement hint
                if (Arrows && minF < 99 && i + 1 < tr.Moves.Count && pc >= 1 && z < -0.2)
                {
                    var mv = tr.Moves[i + 1];
                    if (mv.df != 0)
                    {
                        var e2 = Ev(ei++);
                        e2.Root.Visible = true;
                        e2.Chord.Visible = false; e2.Stroke.Visible = false;
                        e2.Move.Visible = true;
                        double mx = FretX(minF < 99 ? minF : 1);
                        e2.Move.Text = (mv.df > 0 ? "→ " : "← ") + Math.Abs(mv.df);
                        e2.Move.Position = new Vector3((float)(mx + (mv.df > 0 ? FW * 0.95 : -FW * 0.95)), (float)(RowY(minS, n)), (float)z);
                        e2.Move.Modulate = new Color(UiSkin.Cyan, (float)(alpha * 0.9));
                    }
                }
            }
            HideFrom(gi, ei, bi, 0);
            UpdateLiveMarkers(n, now, cx, halfW);
        }

        // A wide open-string target can cover several frets, including adjacent rows.
        // Leave the actual position in the HUD when the two shapes would collide.
        bool CoversNote(double x, double y, double w, double h)
        {
            foreach (var g in _gems)
            {
                if (!g.Root.Visible || !g.Body.Visible) continue;
                var pos = g.Root.Position;
                if (pos.Z < -1.5f) continue;
                var size = g.Body.Scale;
                if (Math.Abs(x - pos.X) < (w + size.X) * .5 + .12 &&
                    Math.Abs(y - pos.Y) < (h + size.Y) * .5 + .08) return true;
            }
            return false;
        }

        void UpdateLiveMarkers(int n, double now, double cx, double halfW)
        {
            int count = Live != null && Live.Active ? Math.Min(Live.Markers.Count, _liveSlots.Count) : 0;
            float alpha = count > 0 ? Live.Alpha : 0f;
            double pulse = 1.0 + 0.045 * Math.Sin(now * 9.0);
            for (int i = 0; i < _liveSlots.Count; i++)
            {
                var slot = _liveSlots[i];
                if (i >= count || alpha <= 0.01f) { slot.Root.Visible = false; continue; }
                var m = Live.Markers[i];
                if (m.String < 1 || m.String > n) { slot.Root.Visible = false; continue; }
                double y = RowY(m.String, n);
                if (!Live.IsChord && m.HasTarget)
                    y += Math.Clamp(m.Cents / 100.0, -1.0, 1.0) * 0.045;
                bool open = m.Fret == 0;
                double w = open ? (m.OpenSolo ? 2.95 : 0.74) : FW * 0.98;
                double h = Live.IsChord ? 0.28 : (open && m.OpenSolo ? 0.56 : 0.62);
                double x = open ? OpenX(cx, halfW, m.OpenSolo) : FretX(m.Fret);
                if (!m.OnTarget && !Live.IsChord && CoversNote(x, y, w * pulse, h * pulse))
                {
                    slot.Root.Hide();
                    continue;
                }
                Color col = m.OnTarget
                    ? UiSkin.Green
                    : m.HasTarget
                        ? UiSkin.Orange.Lerp(UiSkin.Gold, 0.35f)
                        : StrCol(m.String).Lerp(UiSkin.Cyan, 0.35f);
                slot.Root.Visible = true;
                slot.Root.Position = new Vector3((float)x, (float)y, 0.055f);
                slot.Frame.Scale = new Vector3((float)(w * pulse), (float)(h * pulse), 1f);
                slot.FrameMat.SetShaderParameter("aspect", (float)(w / h));
                slot.FrameMat.SetShaderParameter("color", col);
                slot.FrameMat.SetShaderParameter("alpha", alpha * 0.96f);
                slot.FrameMat.SetShaderParameter("pop", m.OnTarget ? 0.85f : 0.45f);
                slot.FrameMat.SetShaderParameter("glow", m.OnTarget ? 1.55f : 1.35f);
                slot.FrameMat.SetShaderParameter("pending", m.OnTarget);
                slot.Halo.Scale = new Vector3((float)(w * 1.45 * pulse), (float)(h * 2.25 * pulse), 1f);
                slot.HaloMat.SetShaderParameter("color", new Color(col, alpha * (m.OnTarget ? 0.58f : 0.44f)));
                bool showNum = !Live.IsChord && !(m.OnTarget && m.HasTarget);
                slot.Num.Visible = showNum;
                if (showNum)
                {
                    string txt = open && m.OpenSolo
                        ? I18n.T("Open string")
                        : ((uint)m.Fret < LiveFretText.Length ? LiveFretText[m.Fret] : m.Fret.ToString());
                    if (slot.Num.Text != txt) slot.Num.Text = txt;
                    slot.Num.Modulate = new Color(col.Lightened(0.55f), alpha);
                    slot.Num.OutlineModulate = new Color(0.02f, 0.03f, 0.08f, alpha * 0.92f);
                    slot.Num.PixelSize = open && m.OpenSolo ? 0.0038f : (m.Fret >= 10 ? 0.0044f : 0.0052f);
                }
            }
        }

        void HideFrom(int gi, int ei, int bi, int _)
        {
            for (int i = gi; i < _gems.Count; i++) _gems[i].Root.Visible = false;
            for (int i = ei; i < _evs.Count; i++) _evs[i].Root.Visible = false;
            for (int i = bi; i < _beats.Count; i++) _beats[i].Root.Visible = false;
        }

        double HalfW() => (CamSpan * 0.5 + 0.7) * FW;

        void UpdateCamera(STrack tr, double pos, double dt)
        {
            double lo = 99, hi = 0;
            if (tr != null)
            {
                int i0 = Player.BisectEvents(pos - 300);
                double lim = pos + 3400 / Math.Max(Zoom, 0.4);
                for (int i = i0; i < tr.Events.Count; i++)
                {
                    var ev = tr.Events[i];
                    if (ev.Tick > lim) break;
                    foreach (var nt in ev.Notes)
                        if (nt.Fret > 0) { lo = Math.Min(lo, nt.Fret); hi = Math.Max(hi, nt.Fret); }
                }
            }
            // Without a song, follow the player's own notes once they leave the view.
            if (tr == null && Live is { Active: true })
                foreach (var m in Live.Markers)
                    if (m.Fret > 0 && Math.Abs(m.Fret - CamCenter) > CamSpan * 0.5) { lo = Math.Min(lo, m.Fret); hi = Math.Max(hi, m.Fret); }
            double targetC = CamCenter, targetS = CamSpan;
            if (hi > 0 && lo < 99)
            {
                targetC = (lo + hi) / 2.0 + 0.0;
                targetS = Math.Max(hi - lo + 4.0, 6.0);
            }
            double a = 1.0 - Math.Exp(-dt * 2.6);
            CamCenter += (targetC - CamCenter) * a;
            CamSpan += (targetS - CamSpan) * (1.0 - Math.Exp(-dt * 1.8));
            double cx = FretX(CamCenter);
            var vr = GetViewport().GetVisibleRect().Size;
            double aspect = vr.Y > 0 ? vr.X / vr.Y : 1.6;
            double tanH = Math.Tan(Mathf.DegToRad(_cam.Fov) * 0.5) * Math.Min(aspect, 2.2);
            // camera high above the neck, looking down it; d (distance behind the strings) is chosen so the neck fills the screen edge to edge
            double Depth(double dd)
            {
                double hc = 2.0 + dd * 0.85, fy = 0.3 - hc, fz = -1.62 * dd, fl = Math.Sqrt(fy * fy + fz * fz);
                return ((MidY - hc) * fy + (-dd) * fz) / fl;       // distance of the strings along the view axis
            }
            double d = NeckHalf / (tanH * 0.97);
            for (int it = 0; it < 3; it++) d = NeckHalf / (tanH * 0.97) * d / Depth(d);
            _cam.Position = new Vector3((float)cx, (float)(2.0 + d * 0.85), (float)d);
            _cam.LookAt(new Vector3((float)cx, 0.3f, (float)(-d * 0.62)), Vector3.Up);
            _cam.VOffset = -0.2f;
            _camReady = true;
        }

        // ---------------------------------------------------------------- hit effects
        void RunFx(STrack tr, double pos, int n, double now, double cx, double zk)
        {
            if (Sess == null) return;
            foreach (var f in Sess.Fx)
            {
                if (f.Restart)
                {
                    foreach (var r in _rings) r.T0 = -10;
                    foreach (var b in _bursts) { b.Visible = false; b.Emitting = false; }
                    foreach (var b in _smallBursts) { b.Visible = false; b.Emitting = false; }
                    _glow.Clear();
                    _impactTime = -10;
                    continue;
                }
                if (now - f.T > .6 || f.Idx < 0 || f.Idx >= tr.Events.Count) continue;
                _impactTime = f.T;
                _failed = f.Grade is "miss" or "wrong";
                if (f == Sess.Milestone)
                    SpawnRing(new Vector3((float)cx, 1.0f, .1f), new Color(ComboColor(f.Combo), .7f), 5.5f, .8);
                var ev = tr.Events[f.Idx];
                double evz = f.Free ? -(ev.Tick - pos) * zk : 0.0;
                SpawnHit(ev, f, now, n, evz);
            }
            Sess.Fx.Clear();
            foreach (var r in _rings)
            {
                double ag = (now - r.T0) / r.Dur;
                r.M.Visible = ag >= 0 && ag < 1.0;
                if (r.M.Visible) r.Mat.SetShaderParameter("progress", (float)ag);
            }
        }

        /// <summary>Screen position (canvas coordinates) of the center of the hit plane.</summary>
        public Vector2 HitScreen()
        {
            if (_cam == null || !_cam.IsInsideTree() || !_camReady) return new Vector2(640, 520);
            var p = _cam.UnprojectPosition(new Vector3((float)FretX(CamCenter), (float)MidY, 0f));
            return p;
        }

        void SpawnRing(Vector3 p, Color c, float size, double dur, bool broken = false)
        {
            var r = _rings[_ringNext]; _ringNext = (_ringNext + 1) % _rings.Count;
            r.M.Position = p; r.M.Scale = new Vector3(size / 2.2f, size / 2.2f, 1);
            r.Mat.SetShaderParameter("color", c); r.Mat.SetShaderParameter("progress", 0f);
            r.Mat.SetShaderParameter("broken", broken);
            r.T0 = Time.GetTicksMsec() / 1000.0; r.Dur = dur; r.M.Visible = true;
        }

        /// <summary>Bends are named in tones, as in tablature: 2 semitones = "1" (full), 1 = "½".</summary>
        internal static string BendLabel(double semitones)
        {
            int quarters = Math.Max(1, (int)Math.Round(semitones * 2));    // a tone has four quarter tones
            string part = (quarters % 4) switch { 1 => "¼", 2 => "½", 3 => "¾", _ => "" };
            return "↑" + (quarters >= 4 ? (quarters / 4).ToString() : "") + part;
        }

        void WarmFx(double cx, double now)
        {
            var r = _rings[^1];
            r.M.Position = new Vector3((float)cx, (float)MidY, -2f);
            r.M.Scale = new Vector3(0.01f, 0.01f, 1f);
            r.Mat.SetShaderParameter("color", new Color(1, 1, 1, 0));
            r.Mat.SetShaderParameter("progress", 0.99f);
            r.Mat.SetShaderParameter("broken", false);
            r.T0 = now - 0.48; r.Dur = 0.5; r.M.Visible = true;
            var b = _bursts[^1];
            b.Position = new Vector3((float)cx, (float)MidY, -2f);
            b.Color = new Color(0, 0, 0, 0);
            b.Visible = true; b.Restart(); b.Emitting = true;
        }

        void SpawnHit(SEvent ev, FxEvent fx, double now, int n, double z)
        {
            string grade = fx.Grade;
            bool good = grade is "perfect" or "good" or "ok";
            int level = GameSession.Multiplier(fx.Combo) - 1;
            var gcol = good ? GameSession.Grades[grade].Color : UiSkin.Red;
            var accent = ComboColor(fx.Combo);
            double cx = FretX(CamCenter);
            int normalCount = 0;
            for (int ni = 0; ni < ev.Notes.Count; ni++)
                if (ev.Notes[ni].Kind == NoteKind.Normal) normalCount++;
            double openX = OpenX(cx, HalfW(), normalCount == 1);
            var notes = ev.Playable();
            // Adjacent strings overlap in projection. Keep the sum of additive flares in check.
            float opacity = good ? 1f / MathF.Sqrt(Math.Max(1, notes.Count)) : 1f;
            foreach (var nt in notes)
            {
                double y = RowY(nt.String, n);
                double x = nt.Fret == 0 ? openX : FretX(nt.Fret);
                var sc = StrCol(nt.String);
                _glow[nt.String] = (now, gcol);
                // A retry leaves the target on screen. Don't burst over its text.
                if (!good && Player.Waiting && fx.Idx == Player.Ei) continue;
                var p = new Vector3((float)x, (float)y, (float)z + 0.1f);
                float size = grade switch { "perfect" => 2.2f, "good" => 1.8f, "ok" => 1.4f, "wrong" => 1.9f, _ => 1.5f };
                SpawnRing(p, new Color(gcol, opacity), size + level * .22f, .5, !good);
                if (grade == "perfect") SpawnRing(p, new Color(accent.Lightened(.5f), opacity * .75f), size * .65f, .32);
                CpuParticles3D b;
                if (grade is "perfect" or "good")
                {
                    b = _bursts[_burstNext]; _burstNext = (_burstNext + 1) % _bursts.Count;
                }
                else
                {
                    b = _smallBursts[_smallBurstNext]; _smallBurstNext = (_smallBurstNext + 1) % _smallBursts.Count;
                }
                b.Visible = true; b.Position = p;
                if (grade == "perfect")
                {
                    b.ScaleAmountMin = 0.65f + level * 0.08f;
                    b.ScaleAmountMax = 1.55f + level * 0.15f;
                    b.InitialVelocityMax = 5.5f + level;
                }
                else if (grade == "good")
                {
                    b.ScaleAmountMin = 0.55f + level * 0.05f;
                    b.ScaleAmountMax = 1.25f + level * 0.10f;
                    b.InitialVelocityMax = 4.8f + level * 0.8f;
                }
                else if (grade == "ok")
                {
                    b.ScaleAmountMin = 0.45f;
                    b.ScaleAmountMax = 1.0f;
                    b.InitialVelocityMax = 4.2f;
                }
                else
                {
                    b.ScaleAmountMin = 0.50f;
                    b.ScaleAmountMax = 1.15f;
                    b.InitialVelocityMax = 4.0f;
                }
                b.Color = good ? sc.Lerp(accent, .25f + level * .2f).Lightened(.25f) : UiSkin.Red;
                b.Direction = good ? new Vector3(0, 1, .2f) : new Vector3(0, -.7f, 1);
                b.Spread = good ? 62 : 45;
                b.Restart(); b.Emitting = true;
            }
        }

        // ---------------------------------------------------------------- scrubbing (called by the HUD input layer)
        bool _drag;
        public void BeginDrag() { _drag = true; }
        public void EndDrag() { _drag = false; }
    }
}
