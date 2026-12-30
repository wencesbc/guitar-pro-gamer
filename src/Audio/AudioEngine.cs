using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using Godot;
using System.Threading;
using System.Threading.Tasks;

namespace GuitarProGamer
{
    internal interface IDuplexSession
    {
        bool HasOutputBuffers { get; }
        double SampleRate { get; }
        double InputLatencySeconds { get; }
        double OutputLatencySeconds { get; }
        double GameOutputLatencySeconds { get; }
        void RefreshLatenciesIfNeeded();
        int ReadInput(Vector2[] dst);
        int ReadOutput(Vector2[] dst);
        void WriteGameAudio(Vector2[] frames, int count, double srcRate);
    }

    /// <summary>Guitar input → amp chain (Godot buses) → output. Keeps copies of the signal for analysis.</summary>
    public partial class AudioEngine : Node
    {
        public static readonly (string key, string label, double def)[] Params =
        {
            ("input", "Input", 5.0), ("gain", "Gain", 5.0), ("bass", "Bass", 5.0), ("mid", "Mid", 6.0),
            ("treble", "Treble", 5.0), ("presence", "Presence", 5.0), ("reverb", "Reverb", 2.0), ("gate", "Noise gate", 2.0),
            ("master", "Volume", 4.0),
        };

        static Dictionary<string, double> P(double gain, double bass, double mid, double treble, double presence, double reverb, double gate) => new()
        { ["gain"] = gain, ["bass"] = bass, ["mid"] = mid, ["treble"] = treble, ["presence"] = presence, ["reverb"] = reverb, ["gate"] = gate };

        public static readonly Dictionary<string, Dictionary<string, double>> Presets = new()
        {
            ["Clean"] = P(2, 5, 5, 6, 5, 3, 1), ["Crunch"] = P(5, 5, 6, 5, 5, 2, 2), ["Lead"] = P(7, 4, 7, 6, 6, 3, 3),
            ["Metal"] = P(9, 6, 3, 6, 7, 1, 5), ["Beginner"] = P(3, 5, 5, 5, 4, 2, 3), ["Bright clean"] = P(1, 4, 5, 7, 6, 3, 1),
            ["Acoustic"] = P(1, 4, 6, 7, 7, 2, 1), ["Jazz"] = P(1, 6, 4, 3, 3, 3, 0), ["Blues"] = P(3, 5, 6, 5, 4, 3, 1),
            ["Funk"] = P(2, 4, 6, 7, 6, 1, 1), ["Ballad"] = P(2, 5, 5, 5, 4, 7, 1), ["Ambient"] = P(1, 5, 4, 6, 4, 9, 0),
            ["Classic rock"] = P(6, 5, 7, 6, 5, 2, 2), ["Hard rock"] = P(7, 5, 6, 6, 6, 1, 3), ["Punk"] = P(8, 4, 6, 7, 7, 0, 3),
            ["Grunge"] = P(8, 6, 5, 4, 4, 1, 4), ["Heavy"] = P(9, 6, 5, 6, 7, 1, 5),
        };

        public static readonly Dictionary<string, string> PresetInfo = new()
        {
            ["Clean"] = "Clean, soft sound to get started.",
            ["Crunch"] = "Light overdrive: soft rock and chords with bite.",
            ["Lead"] = "More gain and mids, for melodies and solos.",
            ["Metal"] = "Heavily distorted with tight bass, for heavy riffs.",
            ["Beginner"] = "Almost clean with a bit of body and a slightly higher noise gate: forgives noises while practicing.",
            ["Bright clean"] = "Clean with open highs, for arpeggios and pop.",
            ["Acoustic"] = "Bright with pronounced mids, imitates a miked acoustic guitar.",
            ["Jazz"] = "Warm and round, with few highs.",
            ["Blues"] = "A touch of overdrive with warm mids.",
            ["Funk"] = "Clean and dry, with crisp highs for rhythmic strumming.",
            ["Ballad"] = "Clean with lots of reverb for long chords.",
            ["Ambient"] = "Clean and very wide, with lots of reverb.",
            ["Classic rock"] = "Medium overdrive with powerful mids, the 70s sound.",
            ["Hard rock"] = "High overdrive and presence, more aggressive.",
            ["Punk"] = "Distorted, bright and dry for fast playing.",
            ["Grunge"] = "Distorted and dark, with fat bass.",
            ["Heavy"] = "Maximum gain with lots of bass and a high noise gate.",
        };

        // Loudness measured per gain value, used to compensate it when switching presets
        static readonly double[] GainRms = { 0.0101, 0.017, 0.047, 0.0939, 0.1319, 0.1574, 0.1727, 0.1809, 0.1852, 0.1876, 0.189 };
        const int Ring = 32768;

        public const string DriverDefault = "default", DriverAsio = "asio", DriverJack = "jack", DriverCoreAudio = "coreaudio";

        public Dictionary<string, double> P_ = new();
        public bool Running;
        bool _muted;
        public bool Muted
        {
            get => _muted;
            set { _muted = value; _ampDsp.SetMuted(value); }
        }
        AudioStreamPlayer _mic;
        AudioStreamPlayer _vstOut;
        AudioStreamGeneratorPlayback _vstPlayback;
        AsioSession _asio;
        CoreAudioSession _coreAudio;
        JackSession _jack;
        readonly AmpDsp _ampDsp = new();
        public readonly VstRack Vst = new();
        public bool BypassBaseAmp { get => Vst.BypassBaseAmp; set => Vst.BypassBaseAmp = value; }
        readonly Vector2[] _asioScratch = new Vector2[4096];
        readonly Vector2[] _outScratch = new Vector2[4096];
        SoftwareMonitor _monitor;
        CancellationTokenSource _routeCancel;
        Task<(bool? verified, string message)> _route;
        public bool Connecting => _route != null;
        public bool WrongInput { get; private set; }
        public bool UsingAsio => _asio != null && _asio.Running;
        public bool UsingJack => _jack != null && _jack.Running;
        public bool UsingCoreAudio => _coreAudio != null && _coreAudio.Running;
        IDuplexSession Duplex => UsingAsio ? _asio : UsingJack ? _jack : UsingCoreAudio ? _coreAudio : null;
        public bool UsingDuplex => Duplex != null;
        public bool AsioHasOutput => UsingAsio && _asio.HasOutputBuffers;
        public bool DuplexHasOutput => Duplex?.HasOutputBuffers == true;
        public string ActiveAsioDriver => UsingAsio ? _asio.DriverName : "";
        public string ActiveAsioChannel => UsingAsio ? _asio.ActiveChannelId : "";
        public string ActiveAsioOutputChannel => UsingAsio ? _asio.ActiveOutputChannelId : "";
        public int AsioBufferSize => UsingAsio ? _asio.BufferSize : 0;
        public string ActiveCoreAudioInputDevice => UsingCoreAudio ? _coreAudio.ActiveInputDevice : "";
        public string ActiveCoreAudioOutputDevice => UsingCoreAudio ? _coreAudio.ActiveOutputDevice : "";
        public string ActiveCoreAudioChannel => UsingCoreAudio ? _coreAudio.ActiveChannelId : "";
        public int CoreAudioBufferSize => UsingCoreAudio ? _coreAudio.BufferSize : 0;
        public string ActiveJackInputDevice => UsingJack ? _jack.ActiveInputDevice : "";
        public string ActiveJackOutputDevice => UsingJack ? _jack.ActiveOutputDevice : "";
        public string ActiveJackChannel => UsingJack ? _jack.ActiveChannelId : "";
        public string ActiveJackOutputChannel => UsingJack ? _jack.ActiveOutputChannelId : "";
        public int JackBufferSize => UsingJack ? _jack.BufferSize : 0;
        int _rawIdx = -1, _ampIdx = -1, _backingIdx = -1, _clickIdx = -1;
        int _masterCapIdx = -1, _masterMuteIdx = -1;
        bool _nudgeMixerOnStart;
        AudioEffectCapture _masterCap;
        AudioEffectAmplify _masterSilencer;
        AudioEffectPitchShift _backingPitch;
        AudioEffectCapture _rawCap, _outCap;
        AudioEffectAmplify _fxGate, _fxMaster;
        AudioEffectDistortion _fxDist;
        AudioEffectEQ6 _fxEq;
        AudioEffectLowPassFilter _fxLp;
        AudioEffectReverb _fxRev;
        AudioEffectSpectrumAnalyzerInstance _specIn, _specOut;
        readonly Dictionary<string, float[]> _ring = new() { ["in"] = new float[Ring], ["out"] = new float[Ring] };
        readonly Dictionary<string, int> _wpos = new() { ["in"] = 0, ["out"] = 0 };
        public double InPeak, OutPeak;       // linear, decay
        public double LastSignal, StartedAt;
        bool _gateOpen = true;
        double _gateDb, _gateCloseT, _gateThr = 0.004, _trimDb;
        public long FramesIn;                // samples received since the last start()
        public double AbsMaxIn;              // highest peak seen; exactly 0.0 = dead input

        public double this[string k] { get => P_[k]; set => P_[k] = value; }

        public static double LoudnessComp(double gain, double target = 0.1, double strength = 0.6)
        {
            double g = Math.Clamp(gain, 0.0, 10.0);
            int i = Math.Min((int)g, 9);
            double rms = GainRms[i] + (GainRms[i + 1] - GainRms[i]) * (g - i);
            return Math.Clamp(Math.Pow(target / rms, strength), 0.5, 4.0);
        }

        public override void _Ready()
        {
            foreach (var k in Params) P_[k.key] = k.def;
            BuildBuses();
            ApplyParams();
        }

        void BuildBuses()
        {
            foreach (var nm in new[] { "Raw", "Amp", "Click", "Backing" })
            {
                int i = AudioServer.GetBusIndex(nm);
                if (i >= 0) AudioServer.RemoveBus(i);
            }
            _ampIdx = AudioServer.BusCount;            // a bus can only send to a lower-index one: Amp before Raw
            AudioServer.AddBus(_ampIdx); AudioServer.SetBusName(_ampIdx, "Amp");
            _rawIdx = AudioServer.BusCount;
            AudioServer.AddBus(_rawIdx); AudioServer.SetBusName(_rawIdx, "Raw");
            _clickIdx = AudioServer.BusCount;
            AudioServer.AddBus(_clickIdx); AudioServer.SetBusName(_clickIdx, "Click");
            _backingIdx = AudioServer.BusCount;
            AudioServer.AddBus(_backingIdx); AudioServer.SetBusName(_backingIdx, "Backing");
            AudioServer.SetBusSend(_backingIdx, "Master");
            _backingPitch = new AudioEffectPitchShift { FftSize = AudioEffectPitchShift.FftSizeEnum.Size2048, Oversampling = 4 };
            AudioServer.AddBusEffect(_backingIdx, _backingPitch);
            AudioServer.SetBusEffectEnabled(_backingIdx, 0, false);
            AudioServer.SetBusSend(_rawIdx, "Amp");
            AudioServer.SetBusSend(_ampIdx, "Master");
            AudioServer.SetBusSend(_clickIdx, "Master");
            _rawCap = new AudioEffectCapture { BufferLength = 0.3f };
            AudioServer.AddBusEffect(_rawIdx, _rawCap);
            AudioServer.AddBusEffect(_rawIdx, new AudioEffectSpectrumAnalyzer());
            var hp = new AudioEffectHighPassFilter { CutoffHz = 90f };
            _fxGate = new AudioEffectAmplify();
            _fxDist = new AudioEffectDistortion { Mode = AudioEffectDistortion.ModeEnum.Atan, KeepHfHz = 2500f };
            _fxEq = new AudioEffectEQ6();
            _fxLp = new AudioEffectLowPassFilter();
            _fxRev = new AudioEffectReverb { RoomSize = 0.55f, Damping = 0.55f, Dry = 1f, Wet = 0.1f };
            _fxMaster = new AudioEffectAmplify();
            var lim = new AudioEffectHardLimiter { CeilingDb = -1f };
            _outCap = new AudioEffectCapture { BufferLength = 0.3f };
            var sa = new AudioEffectSpectrumAnalyzer { FftSize = AudioEffectSpectrumAnalyzer.FftSizeEnum.Size4096 };
            foreach (var e in new AudioEffect[] { hp, _fxGate, _fxDist, _fxEq, _fxLp, _fxRev, _fxMaster, lim, _outCap, sa })
                AudioServer.AddBusEffect(_ampIdx, e);
            _specIn = AudioServer.GetBusEffectInstance(_rawIdx, 1) as AudioEffectSpectrumAnalyzerInstance;
            _specOut = AudioServer.GetBusEffectInstance(_ampIdx, 9) as AudioEffectSpectrumAnalyzerInstance;

            // Master capture + silencer bridge Godot's Click/Backing/SongPreview into ASIO output.
            for (int i = AudioServer.GetBusEffectCount(0) - 1; i >= 0; i--)
            {
                string rn = AudioServer.GetBusEffect(0, i)?.ResourceName ?? "";
                if (rn == "GpgMasterCap" || rn == "GpgMasterMute") AudioServer.RemoveBusEffect(0, i);
            }
            _masterCap = new AudioEffectCapture { BufferLength = 0.2f, ResourceName = "GpgMasterCap" };
            _masterCapIdx = AudioServer.GetBusEffectCount(0);
            AudioServer.AddBusEffect(0, _masterCap);
            AudioServer.SetBusEffectEnabled(0, _masterCapIdx, false);
            _masterSilencer = new AudioEffectAmplify { VolumeDb = -100f, ResourceName = "GpgMasterMute" };
            _masterMuteIdx = AudioServer.GetBusEffectCount(0);
            AudioServer.AddBusEffect(0, _masterSilencer);
            AudioServer.SetBusEffectEnabled(0, _masterMuteIdx, false);
        }

        public void SetParam(string k, double v) { P_[k] = v; ApplyParams(); }

        static double Db(double v) => (v - 5.0) * 3.0;

        public void ApplyParams()
        {
            double g = P_["gain"];
            _trimDb = (P_["input"] - 5.0) * 0.4 * 6.02;
            _fxDist.PreGain = (float)Math.Clamp(20.0 * Math.Log10(1.0 + g * g * 0.35), 0.0, 40.0);
            _fxDist.Drive = (float)Math.Clamp(g / 10.0, 0.0, 1.0);
            _fxDist.PostGain = (float)(2.0 - g * 0.25);
            AudioServer.SetBusEffectEnabled(_ampIdx, 2, g >= 1.5);
            _fxEq.SetBandGainDb(0, (float)(Db(P_["bass"]) * 0.5));
            _fxEq.SetBandGainDb(1, (float)Db(P_["bass"]));
            _fxEq.SetBandGainDb(2, (float)(Db(P_["mid"]) * 0.7));
            _fxEq.SetBandGainDb(3, (float)Db(P_["mid"]));
            _fxEq.SetBandGainDb(4, (float)(Db(P_["treble"]) + Db(P_["presence"]) * 0.4));
            _fxEq.SetBandGainDb(5, (float)(Db(P_["presence"]) * 0.8));
            _fxLp.CutoffHz = (float)(7000.0 - g * 120.0);
            _fxRev.Wet = (float)(P_["reverb"] / 10.0 * 0.45);
            double m = Math.Pow(P_["master"] / 10.0, 2.0) * 1.2 * LoudnessComp(g);
            _fxMaster.VolumeDb = P_["master"] > 0.0 ? (float)(20.0 * Math.Log10(Math.Max(m, 0.0001)) + 12.0) : -80f;
            _gateThr = P_["gate"] / 10.0 * 0.02 * 1.4;
            ApplyGateDb();
            _ampDsp.SetParams(P_, Muted);
        }

        void ApplyGateDb() => _fxGate.VolumeDb = (float)(_trimDb + _gateDb);

        public void SetPreset(string name)
        {
            Dictionary<string, double> d = null;
            if (Presets.TryGetValue(name, out var pd)) d = pd;
            else if (Cfg.GetNode("user_presets") is System.Text.Json.Nodes.JsonObject up && up[name] is System.Text.Json.Nodes.JsonObject u)
            {
                d = new();
                foreach (var kv in u) d[kv.Key] = Cfg.Num(kv.Value);
            }
            if (d == null) return;
            foreach (var kv in d) P_[kv.Key] = kv.Value;
            ApplyParams();
        }

        public string[] InputDevices() => AudioServer.GetInputDeviceList();
        public string[] OutputDevices() => AudioServer.GetOutputDeviceList();
        public AsioDriverInfo[] AsioDrivers() => AsioSession.ListDrivers();
        public AsioChannelDesc[] AsioInputChannels() => UsingAsio ? _asio.InputChannels : Array.Empty<AsioChannelDesc>();
        public AsioChannelDesc[] AsioOutputChannels() => UsingAsio ? _asio.OutputChannels : Array.Empty<AsioChannelDesc>();
        public CoreAudioDeviceInfo[] CoreAudioInputDevices() => CoreAudioSession.ListInputDevices();
        public CoreAudioDeviceInfo[] CoreAudioOutputDevices() => CoreAudioSession.ListOutputDevices();
        public AsioChannelDesc[] CoreAudioInputChannels() => UsingCoreAudio ? _coreAudio.InputChannels : Array.Empty<AsioChannelDesc>();
        public double AsioInputLatency() => UsingAsio ? _asio.InputLatencySeconds : 0.0;
        public double AsioOutputLatency() => UsingAsio ? _asio.OutputLatencySeconds : 0.0;
        public double AsioRoundtripLatency() => UsingAsio ? _asio.InputLatencySeconds + _asio.OutputLatencySeconds : 0.0;
        public JackDeviceGroup[] JackInputDevices() => JackSession.ListInputDevices();
        public JackDeviceGroup[] JackOutputDevices() => JackSession.ListOutputDevices();
        public AsioChannelDesc[] JackInputChannels() => UsingJack ? _jack.InputChannels : Array.Empty<AsioChannelDesc>();
        public AsioChannelDesc[] JackOutputChannels() => UsingJack ? _jack.OutputChannels : Array.Empty<AsioChannelDesc>();
        public double JackInputLatency() => UsingJack ? _jack.InputLatencySeconds : 0.0;
        public double JackOutputLatency() => UsingJack ? _jack.OutputLatencySeconds : 0.0;
        public double DuplexInputLatency() => Duplex?.InputLatencySeconds ?? 0.0;
        public double DuplexOutputLatency() => Duplex?.OutputLatencySeconds ?? 0.0;
        public void OpenAsioControlPanel() => _asio?.OpenControlPanel();
        public bool ConsumeAsioReset()
        {
            bool asioReset = _asio != null && _asio.ConsumeResetRequest();
            bool jackReset = _jack != null && _jack.ConsumeResetRequest();
            if (asioReset) _nudgeMixerOnStart = true;
            return asioReset || jackReset || (_coreAudio?.ConsumeResetRequest() ?? false);
        }

        void SetMasterBridgeEnabled(bool enabled)
        {
            if (_masterCapIdx >= 0) AudioServer.SetBusEffectEnabled(0, _masterCapIdx, enabled);
            if (_masterMuteIdx >= 0) AudioServer.SetBusEffectEnabled(0, _masterMuteIdx, enabled);
            _masterCap?.ClearBuffer();
        }

        /// <summary>Returns "" if all is well, or an error message.</summary>
        public string Start(string inputDev, string outputDev, string driverMode = DriverDefault, string asioChannel = "0", string asioOutChannel = "0+1", int preferredBuffer = 128, int preferredSampleRate = 48000)
        {
            Stop();
            FramesIn = 0; AbsMaxIn = 0.0;
            GD.Print($"[audio] start: mode='{driverMode}' requested input='{inputDev}' output='{outputDev}' ch='{asioChannel}' outCh='{asioOutChannel}' buf={preferredBuffer} rate={preferredSampleRate}");

            if (driverMode == DriverAsio && AsioSession.IsSupported)
            {
                if (_nudgeMixerOnStart)
                {
                    _nudgeMixerOnStart = false;
                    // Re-open Godot's WASAPI mixer after a hardware sample-rate reset so Click/Backing stay alive.
                    try
                    {
                        var outs = AudioServer.GetOutputDeviceList();
                        string cur = AudioServer.OutputDevice;
                        if (outs.Length > 0 && cur != "Default") AudioServer.OutputDevice = "Default";
                    }
                    catch { }
                }

                IntPtr hwnd = IntPtr.Zero;
                try { hwnd = (IntPtr)DisplayServer.WindowGetNativeHandle(DisplayServer.HandleType.WindowHandle); }
                catch { hwnd = IntPtr.Zero; }

                _asio = new AsioSession();
                double preferredRate = AudioServer.GetMixRate() > 0 ? AudioServer.GetMixRate() : 48000.0;
                string asioErr = _asio.Start(
                    new AsioConfig
                    {
                        DriverName = inputDev,
                        InputChannelSpec = string.IsNullOrWhiteSpace(asioChannel) ? "0" : asioChannel,
                        OutputChannelSpec = string.IsNullOrWhiteSpace(asioOutChannel) ? "0+1" : asioOutChannel,
                        EnableOutput = true,
                        PreferredSampleRate = preferredRate,
                    },
                    hwnd,
                    rate =>
                    {
                        _ampDsp.Prepare(rate);
                        _ampDsp.SetParams(P_, Muted);
                    },
                    (inBufs, inCount, outBufs, outCount, frames) =>
                        _ampDsp.Process(inBufs[0], inCount >= 2 ? inBufs[1] : null, inCount, outBufs[0], outCount >= 2 ? outBufs[1] : null, frames, Vst, Vst.BypassBaseAmp));
                if (asioErr != "")
                {
                    GD.Print($"[audio] ASIO start failed: {asioErr}");
                    _asio.Dispose();
                    _asio = null;
                    return I18n.T("Could not open the ASIO driver.");
                }

                Vst.ConfigureAudio(_asio.SampleRate, Math.Max(_asio.BufferSize, 4096));

                SetMasterBridgeEnabled(_asio.HasOutputBuffers);
                if (_rawIdx >= 0) AudioServer.SetBusMute(_rawIdx, true);
                if (_ampIdx >= 0) AudioServer.SetBusMute(_ampIdx, true);
                GD.Print($"[audio]   ASIO duplex driver='{_asio.DriverName}' in='{_asio.ActiveChannelId}' out='{_asio.ActiveOutputChannelId}' rate={_asio.SampleRate} Hz buf={_asio.BufferSize} inLat={_asio.InputLatencySeconds * 1000.0:F1} ms outLat={_asio.OutputLatencySeconds * 1000.0:F1} ms total={(_asio.InputLatencySeconds + _asio.OutputLatencySeconds) * 1000.0:F1} ms");
                if (!_asio.HasOutputBuffers)
                    GD.Print("[audio]   ASIO driver has no active output buffers; guitar monitoring disabled.");
                Running = true;
                StartedAt = Time.GetTicksMsec() / 1000.0;
                LastSignal = 0;
                _gateOpen = true; _gateDb = 0.0;
                ApplyGateDb();
                return "";
            }

            if (driverMode == DriverCoreAudio && CoreAudioSession.IsSupported)
            {
                _coreAudio = new CoreAudioSession();
                string caErr = _coreAudio.Start(
                    new CoreAudioConfig
                    {
                        InputDevice = inputDev,
                        InputChannelSpec = string.IsNullOrWhiteSpace(asioChannel) ? "0" : asioChannel,
                        OutputDevice = outputDev,
                        OutputChannelSpec = string.IsNullOrWhiteSpace(asioOutChannel) ? "0+1" : asioOutChannel,
                        EnableOutput = true,
                        PreferredBufferSize = preferredBuffer,
                        PreferredSampleRate = preferredSampleRate,
                    },
                    rate =>
                    {
                        _ampDsp.Prepare(rate);
                        _ampDsp.SetParams(P_, Muted);
                        Vst.ConfigureAudio(rate, Math.Max(_coreAudio.BufferSize, 4096));
                    },
                    (inBufs, inCount, outBufs, outCount, frames) =>
                        _ampDsp.Process(inBufs[0], inCount >= 2 ? inBufs[1] : null, inCount, outBufs[0], outCount >= 2 ? outBufs[1] : null, frames, Vst, Vst.BypassBaseAmp));
                if (caErr != "")
                {
                    GD.Print($"[audio] CoreAudio start failed: {caErr}");
                    _coreAudio.Dispose();
                    _coreAudio = null;
                    return I18n.T("Could not open CoreAudio device.");
                }

                SetMasterBridgeEnabled(_coreAudio.HasOutputBuffers);
                if (_rawIdx >= 0) AudioServer.SetBusMute(_rawIdx, true);
                if (_ampIdx >= 0) AudioServer.SetBusMute(_ampIdx, true);
                GD.Print($"[audio]   CoreAudio duplex in='{_coreAudio.ActiveInputDevice}' ch='{_coreAudio.ActiveChannelId}' out='{_coreAudio.ActiveOutputDevice}' outCh='{_coreAudio.ActiveOutputChannelId}' rate={_coreAudio.SampleRate} Hz buf={_coreAudio.BufferSize} inLat={_coreAudio.InputLatencySeconds * 1000.0:F1} ms outLat={_coreAudio.OutputLatencySeconds * 1000.0:F1} ms total={(_coreAudio.InputLatencySeconds + _coreAudio.OutputLatencySeconds) * 1000.0:F1} ms");
                if (!_coreAudio.HasOutputBuffers)
                    GD.Print("[audio]   CoreAudio has no active output buffers; guitar monitoring disabled.");
                Running = true;
                StartedAt = Time.GetTicksMsec() / 1000.0;
                LastSignal = 0;
                _gateOpen = true; _gateDb = 0.0;
                ApplyGateDb();
                return "";
            }

            if (driverMode == DriverJack && JackSession.IsSupported)
            {
                _jack = new JackSession();
                string jackErr = _jack.Start(
                    new JackConfig
                    {
                        InputDevice = inputDev,
                        InputChannelSpec = string.IsNullOrWhiteSpace(asioChannel) ? "0" : asioChannel,
                        OutputDevice = outputDev,
                        OutputChannelSpec = string.IsNullOrWhiteSpace(asioOutChannel) ? "0+1" : asioOutChannel,
                        EnableOutput = true,
                        PreferredBufferSize = preferredBuffer,
                        PreferredSampleRate = preferredSampleRate,
                    },
                    rate =>
                    {
                        _ampDsp.Prepare(rate);
                        _ampDsp.SetParams(P_, Muted);
                    },
                    (inBufs, inCount, outBufs, outCount, frames) =>
                        _ampDsp.Process(inBufs[0], inCount >= 2 ? inBufs[1] : null, inCount, outBufs[0], outCount >= 2 ? outBufs[1] : null, frames, Vst, Vst.BypassBaseAmp));
                if (jackErr != "")
                {
                    GD.Print($"[audio] JACK start failed: {jackErr}");
                    _jack.Dispose();
                    _jack = null;
                    return I18n.T("Could not connect to JACK / PipeWire.");
                }

                Vst.ConfigureAudio(_jack.SampleRate, Math.Max(_jack.BufferSize, 4096));

                SetMasterBridgeEnabled(_jack.HasOutputBuffers);
                if (_rawIdx >= 0) AudioServer.SetBusMute(_rawIdx, true);
                if (_ampIdx >= 0) AudioServer.SetBusMute(_ampIdx, true);
                GD.Print($"[audio]   JACK duplex in='{_jack.ActiveInputDevice}' ch='{_jack.ActiveChannelId}' out='{_jack.ActiveOutputDevice}' outCh='{_jack.ActiveOutputChannelId}' rate={_jack.SampleRate} Hz buf={_jack.BufferSize} inLat={_jack.InputLatencySeconds * 1000.0:F1} ms outLat={_jack.OutputLatencySeconds * 1000.0:F1} ms total={(_jack.InputLatencySeconds + _jack.OutputLatencySeconds) * 1000.0:F1} ms");
                if (!_jack.HasOutputBuffers)
                    GD.Print("[audio]   JACK has no active output ports; guitar monitoring disabled.");
                Running = true;
                StartedAt = Time.GetTicksMsec() / 1000.0;
                LastSignal = 0;
                _gateOpen = true; _gateDb = 0.0;
                ApplyGateDb();
                return "";
            }

            SetMasterBridgeEnabled(false);
            AudioServer.OutputDevice = outputDev != "" ? outputDev : "Default";
            if (_rawIdx >= 0) { AudioServer.SetBusEffectEnabled(_rawIdx, 0, true); AudioServer.SetBusMute(_rawIdx, false); }
            bool checkRoute = OS.GetName() == "Linux" && AudioServer.GetDriverName() == "PulseAudio"
                && inputDev != "" && inputDev != "Default" && PulseInput.Available;
            // Do not request a second asynchronous device switch while routing the
            // live Pulse stream. It can replace the verified stream on restart.
            if (!checkRoute) AudioServer.InputDevice = inputDev != "" ? inputDev : "Default";
            AudioServer.SetBusMute(_ampIdx, Muted || checkRoute);
            _mic = new AudioStreamPlayer { Stream = new AudioStreamMicrophone(), Bus = "Raw" };
            AddChild(_mic);
            _mic.Play();
            GD.Print($"[audio]   active input='{AudioServer.InputDevice}' output='{AudioServer.OutputDevice}' mic.playing={_mic.Playing} mix={AudioServer.GetMixRate()} Hz latency={AudioServer.GetOutputLatency() * 1000.0:F1} ms");
            if (!_mic.Playing)
            {
                _mic.QueueFree(); _mic = null;
                return I18n.T("Could not open the audio input.");
            }
            Running = true;
            double mixRate = AudioServer.GetMixRate() > 0 ? AudioServer.GetMixRate() : 48000.0;
            _ampDsp.Prepare(mixRate);
            _ampDsp.SetParams(P_, Muted);
            Vst.ConfigureAudio(mixRate, 4096);
            if (checkRoute)
            {
                _routeCancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var token = _routeCancel.Token;
                _route = Task.Run(() => PulseInput.Route(inputDev, token), token);
            }
            StartedAt = Time.GetTicksMsec() / 1000.0;
            LastSignal = 0;
            _gateOpen = true; _gateDb = 0.0;
            ApplyGateDb();

            return "";
        }

        void CancelRoute()
        {
            _routeCancel?.Cancel();
            _routeCancel?.Dispose();
            _routeCancel = null;
            _route = null;
        }

        public override void _ExitTree() { Stop(); Vst.Dispose(); }

        public void Stop()
        {
            CancelRoute();
            Running = WrongInput = false;
            if (_asio != null) { _asio.Dispose(); _asio = null; }
            if (_coreAudio != null) { _coreAudio.Dispose(); _coreAudio = null; }
            if (_jack != null) { _jack.Dispose(); _jack = null; }
            StopMonitor();
            if (_vstOut != null) { _vstOut.Stream = null; _vstOut.QueueFree(); _vstOut = null; }
            SetMasterBridgeEnabled(false);
            if (_rawIdx >= 0) { AudioServer.SetBusEffectEnabled(_rawIdx, 0, true); AudioServer.SetBusMute(_rawIdx, false); }
            Array.Clear(_ring["in"]);
            Array.Clear(_ring["out"]);
            if (_mic != null) { _mic.Stop(); _mic.QueueFree(); _mic = null; }
            _rawCap?.ClearBuffer();
            _outCap?.ClearBuffer();
            InPeak = 0; OutPeak = 0;
        }

        void Push(string which, Vector2[] frames) => Push(which, frames, frames.Length);

        void Push(string which, Vector2[] frames, int count)
        {
            var r = _ring[which];
            int w = _wpos[which];
            for (int i = 0; i < count; i++)
            {
                var f = frames[i];
                r[w] = (f.X + f.Y) * 0.5f;
                if (++w >= Ring) w = 0;
            }
            _wpos[which] = w;
            if (which == "in") FramesIn += count;
        }

        /// <summary>Test hook: feeds synthetic input samples as if they came from the guitar.</summary>
        public void PushInput(Vector2[] frames) => Push("in", frames);

        /// <summary>The last n mono samples of the "in" or "out" signal.</summary>
        public float[] Snapshot(string which, int n)
        {
            var r = _ring[which];
            int w = _wpos[which];
            n = Math.Min(n, Ring);
            var o = new float[n];
            int start = w - n;
            if (start >= 0) Array.Copy(r, start, o, 0, n);
            else
            {
                Array.Copy(r, Ring + start, o, 0, -start);
                Array.Copy(r, 0, o, -start, w);
            }
            return o;
        }

        /// <summary>Copies the last n mono samples of the "in" or "out" signal into dst without allocating.</summary>
        public int CopySnapshot(string which, float[] dst, int n)
        {
            var r = _ring[which];
            int w = _wpos[which];
            n = Math.Min(Math.Min(n, Ring), dst.Length);
            if (n <= 0) return 0;
            int start = w - n;
            if (start >= 0) Array.Copy(r, start, dst, 0, n);
            else
            {
                Array.Copy(r, Ring + start, dst, 0, -start);
                Array.Copy(r, 0, dst, -start, w);
            }
            return n;
        }

        public int WindowSize(int samplesAt48k)
        {
            int mult = Math.Max(1, Dsp.SpectrumDecimation(MixRate()) / 2);
            return Math.Clamp(samplesAt48k * mult, samplesAt48k, Ring);
        }

        /// <summary>Returns a pooled buffer holding a sample-rate-scaled mono window; caller returns buf to ArrayPool.</summary>
        public (float[] buf, int len) RentSnapshotWindow(string which, int samplesAt48k)
        {
            int len = WindowSize(samplesAt48k);
            var buf = ArrayPool<float>.Shared.Rent(len);
            int got = CopySnapshot(which, buf, len);
            return (buf, got);
        }

        /// <summary>Returns a sample-rate-scaled mono window matching the duration of samplesAt48k at 48 kHz.</summary>
        public float[] SnapshotWindow(string which, int samplesAt48k) => Snapshot(which, WindowSize(samplesAt48k));

        /// <summary>Delay heard on the backing, clicks and guide. Guitar effects never delay these buses.</summary>
        public double OutputLatency() => Duplex is { HasOutputBuffers: true } session ? session.GameOutputLatencySeconds : AudioServer.GetOutputLatency();

        public double MonitorOutputLatency()
        {
            double device = DuplexHasOutput ? DuplexOutputLatency() : AudioServer.GetOutputLatency();
            double rate = MixRate();
            return device + (rate > 0 && (!UsingDuplex || DuplexHasOutput) ? Vst.TotalLatencySamples / rate : 0);
        }
        public double MixRate() => Duplex?.SampleRate ?? AudioServer.GetMixRate();

        public override void _Process(double dt)
        {
            if (!Running) return;
            if (_route != null)
            {
                if (!_route.IsCompleted) return;
                var (verified, message) = _route.IsCompletedSuccessfully ? _route.Result : (false, "routing timed out");
                GD.Print($"[audio] PulseAudio: {message}");
                CancelRoute();
                WrongInput = verified == false;
                _rawCap.ClearBuffer();
                _outCap.ClearBuffer();
            }
            if (WrongInput) return;
            if (Duplex is { } session)
            {
                if (session is JackSession)
                {
                    if (_jack.ConsumeSampleRateChange(out double newRate))
                    {
                        _ampDsp.Prepare(newRate);
                        _ampDsp.SetParams(P_, Muted);
                        Vst.ConfigureAudio(newRate, Math.Max(_jack.BufferSize, 4096));
                        GD.Print($"[audio]   JACK sample rate updated in-place to {newRate} Hz (buf={_jack.BufferSize})");
                    }
                }
                session.RefreshLatenciesIfNeeded();
                bool gotIn = false;
                double pk = 0;
                for (int iter = 0; iter < 4; iter++)
                {
                    int n = session.ReadInput(_asioScratch);
                    if (n <= 0) break;
                    gotIn = true;
                    Push("in", _asioScratch, n);
                    for (int i = 0; i < n; i++)
                        pk = Math.Max(pk, Math.Max(Math.Abs(_asioScratch[i].X), Math.Abs(_asioScratch[i].Y)));
                    if (n < _asioScratch.Length) break;
                }
                if (gotIn)
                {
                    AbsMaxIn = Math.Max(AbsMaxIn, pk);
                    InPeak = Math.Max(InPeak * 0.9, pk);
                }
                else InPeak *= 0.9;

                bool gotOut = false;
                double po = 0;
                for (int iter = 0; iter < 4; iter++)
                {
                    int m = session.ReadOutput(_outScratch);
                    if (m <= 0) break;
                    gotOut = true;
                    Push("out", _outScratch, m);
                    for (int i = 0; i < m; i++)
                        po = Math.Max(po, Math.Max(Math.Abs(_outScratch[i].X), Math.Abs(_outScratch[i].Y)));
                    if (m < _outScratch.Length) break;
                }
                if (gotOut) OutPeak = Math.Max(OutPeak * 0.9, po);
                else OutPeak *= 0.9;

                if (DuplexHasOutput && _masterCap != null)
                {
                    int avail = _masterCap.GetFramesAvailable();
                    if (avail > 0)
                    {
                        var gm = _masterCap.GetBuffer(avail);
                        session.WriteGameAudio(gm, gm.Length, AudioServer.GetMixRate());
                    }
                }

                double duplexNow = Time.GetTicksMsec() / 1000.0;
                if (InPeak > 0.002) LastSignal = duplexNow;
                return;
            }
            bool useSoftwareChain = Vst.HasActiveSlots || Vst.BypassBaseAmp;
            int rawN = _rawCap.GetFramesAvailable();
            Vector2[] rawFrames = null;
            if (rawN > 0)
            {
                rawFrames = _rawCap.GetBuffer(rawN);
                Push("in", rawFrames);
                double pk = 0;
                foreach (var f in rawFrames) pk = Math.Max(pk, Math.Max(Math.Abs(f.X), Math.Abs(f.Y)));
                AbsMaxIn = Math.Max(AbsMaxIn, pk);
                InPeak = Math.Max(InPeak * 0.9, pk);
            }
            else InPeak *= 0.9;
            if (useSoftwareChain)
            {
                AudioServer.SetBusMute(_ampIdx, true);
                EnsureVstOutputPlayer();
                if (rawFrames != null) _monitor?.Submit(rawFrames);
                double po = 0;
                for (int iter = 0; iter < 4; iter++)
                {
                    int n = _monitor?.Read(_outScratch) ?? 0;
                    if (n <= 0) break;
                    Push("out", _outScratch, n);
                    for (int i = 0; i < n; i++)
                        po = Math.Max(po, Math.Max(Math.Abs(_outScratch[i].X), Math.Abs(_outScratch[i].Y)));
                }
                OutPeak = Math.Max(OutPeak * 0.9, po);
            }
            else
            {
                if (_monitor != null)
                {
                    StopMonitor();
                    _outCap.ClearBuffer();
                }
                int outM = _outCap.GetFramesAvailable();
                if (outM > 0)
                {
                    var fo = _outCap.GetBuffer(outM);
                    Push("out", fo);
                    double po = 0;
                    foreach (var f in fo) po = Math.Max(po, Math.Max(Math.Abs(f.X), Math.Abs(f.Y)));
                    OutPeak = Math.Max(OutPeak * 0.9, po);
                }
                else OutPeak *= 0.9;
            }
            double now = Time.GetTicksMsec() / 1000.0;
            if (InPeak > 0.002) LastSignal = now;
            // noise gate: opens instantly, closes in 3 steps after a pause
            if (InPeak > _gateThr) { _gateOpen = true; _gateCloseT = now + 0.12; }
            else if (now > _gateCloseT) _gateOpen = false;
            double target = (_gateOpen || _gateThr <= 0.0) ? 0.0 : -45.0;
            if (target > _gateDb) _gateDb = target;
            else if (target < _gateDb) _gateDb = Math.Max(_gateDb - 15.0, target);
            ApplyGateDb();
            if (!useSoftwareChain) AudioServer.SetBusMute(_ampIdx, Muted);
        }

        void StopMonitor()
        {
            _monitor?.Dispose();
            _monitor = null;
            _vstOut?.Stop();
            _vstPlayback?.Dispose();
            _vstPlayback = null;
        }

        void EnsureVstOutputPlayer()
        {
            if (_vstOut == null)
            {
                var gen = new AudioStreamGenerator
                {
                    MixRate = (float)(AudioServer.GetMixRate() > 0 ? AudioServer.GetMixRate() : 48000.0),
                    BufferLength = 0.02f,
                };
                _vstOut = new AudioStreamPlayer { Stream = gen, Bus = "Master" };
                AddChild(_vstOut);
            }
            if (!_vstOut.Playing)
            {
                if (_monitor != null) StopMonitor();
                _vstOut.Play();
                _vstPlayback = _vstOut.GetStreamPlayback() as AudioStreamGeneratorPlayback;
                if (_vstPlayback != null) _monitor = new SoftwareMonitor(_ampDsp, Vst, _vstPlayback);
            }
        }

        /// <summary>Spectrum column (dB) with n logarithmic bands between fmin and fmax.</summary>
        public float[] SpectrumColumn(string which, int n, double fmin = 70.0, double fmax = 5000.0)
        {
            if (UsingDuplex || (which == "out" && (Vst.HasActiveSlots || Vst.BypassBaseAmp)))
            {
                var (buf, len) = RentSnapshotWindow(which, 4096);
                Spectrum sp;
                try { sp = Dsp.ComputeSpectrum(buf.AsSpan(0, len), MixRate()); }
                finally { ArrayPool<float>.Shared.Return(buf); }
                var ao = new float[n];
                if (sp.Mag == null || sp.Mag.Length == 0 || sp.Df <= 0) return ao;
                double prevF = fmin;
                for (int i = 0; i < n; i++)
                {
                    double f1 = fmin * Math.Pow(fmax / fmin, (double)(i + 1) / n);
                    int lo = Math.Clamp((int)Math.Floor(prevF / sp.Df), 0, sp.Mag.Length - 1);
                    int hi = Math.Clamp((int)Math.Ceiling(f1 / sp.Df), lo, sp.Mag.Length - 1);
                    float peak = 0f;
                    for (int k = lo; k <= hi; k++) if (sp.Mag[k] > peak) peak = sp.Mag[k];
                    ao[i] = (float)(20.0 * Math.Log10(Math.Max(peak, 1e-9)));
                    prevF = f1;
                }
                return ao;
            }
            var inst = which == "in" ? _specIn : _specOut;
            var o = new float[n];
            if (inst == null) return o;
            double prev = fmin;
            for (int i = 0; i < n; i++)
            {
                double f1 = fmin * Math.Pow(fmax / fmin, (double)(i + 1) / n);
                var mg = inst.GetMagnitudeForFrequencyRange((float)prev, (float)f1, AudioEffectSpectrumAnalyzerInstance.MagnitudeMode.Max);
                o[i] = (float)(20.0 * Math.Log10(Math.Max((mg.X + mg.Y) * 0.5, 1e-9)));
                prev = f1;
            }
            return o;
        }

        public void SetBackingVolume(double v) { if (_backingIdx >= 0) AudioServer.SetBusVolumeDb(_backingIdx, (float)Mathf.LinearToDb(Math.Max(v, 0.0001))); }

        /// <summary>Speed of the backing song: speeds up/slows down the audio and corrects the pitch so it does not change.</summary>
        public void SetBackingSpeed(double speed)
        {
            if (_backingIdx < 0) return;
            AudioServer.SetBusEffectEnabled(_backingIdx, 0, Math.Abs(speed - 1.0) > 0.001);
            _backingPitch.PitchScale = (float)(1.0 / Math.Max(speed, 0.1));
        }
    }

    /// <summary>Non-ASIO monitoring. Only the main thread touches scene nodes.
    /// The audio worker owns the plugin calls and writes to the generator's ring buffer.</summary>
    internal sealed class SoftwareMonitor : IDisposable
    {
        readonly AsioRingBuffer _input = new(), _output = new();
        readonly AutoResetEvent _wake = new(false);
        readonly Thread _thread;
        volatile bool _stopping;

        public SoftwareMonitor(AmpDsp amp, VstRack rack, AudioStreamGeneratorPlayback playback)
        {
            _thread = new Thread(() => Run(amp, rack, playback)) { IsBackground = true, Name = "Guitar monitor" };
            _thread.Start();
        }

        public void Submit(Vector2[] frames)
        {
            _input.WriteStereo(frames, frames.Length);
            _wake.Set();
        }

        public int Read(Vector2[] frames) => _output.Read(frames);

        void Run(AmpDsp amp, VstRack rack, AudioStreamGeneratorPlayback playback)
        {
            const int block = 2048;
            var frames = new Vector2[block];
            var left = new float[block];
            var right = new float[block];
            while (!_stopping)
            {
                int n = _input.Read(frames);
                if (n == 0) { _wake.WaitOne(); continue; }
                for (int i = 0; i < n; i++)
                {
                    left[i] = frames[i].X;
                    right[i] = frames[i].Y;
                }
                amp.Process(left, right, 2, left, right, n, rack, rack.BypassBaseAmp);
                _output.WriteStereo(left, right, n);
                int count = Math.Min(n, playback.GetFramesAvailable());
                for (int i = 0; i < count; i++)
                    frames[i] = new Vector2(left[n - count + i], right[n - count + i]);
                if (count > 0) playback.PushBuffer(frames.AsSpan(0, count));
            }
        }

        public void Dispose()
        {
            _stopping = true;
            _wake.Set();
            _thread.Join();
            _wake.Dispose();
        }
    }
}
