using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using Godot;

namespace GuitarProGamer
{
    public readonly record struct JackDeviceGroup(string Name, string[] Ports);

    public sealed class JackConfig
    {
        public string InputDevice = "";
        public string InputChannelSpec = "0";
        public string OutputDevice = "";
        public string OutputChannelSpec = "0+1";
        public bool EnableOutput = true;
        public int PreferredBufferSize = 128;
        public int PreferredSampleRate = 48000;
    }

    /// <summary>Full-duplex real-time JACK / PipeWire audio session for Linux (equivalent to AsioSession on Windows).</summary>
    public sealed class JackSession : IDisposable, IDuplexSession
    {
        public static bool IsSupported => JackNative.IsSupported;

        readonly AsioRingBuffer _ring = new(32768);
        readonly AsioRingBuffer _outRing = new(32768);
        volatile AsioGameQueue _gameOutRing;
        readonly Vector2[] _resampleScratch = new Vector2[8192];
        double _resamplePos;
        Vector2 _lastGameFrame;
        GCLatencyMode _prevGcMode;
        bool _gcModeChanged;

        IntPtr _client;
        IntPtr[] _inPorts = Array.Empty<IntPtr>();
        IntPtr[] _outPorts = Array.Empty<IntPtr>();
        string[] _connectedSrcs = Array.Empty<string>();
        string[] _connectedDsts = Array.Empty<string>();

        // Keep strong references to native callbacks until after JackNative.ClientClose().
        JackNative.ProcessCallback _cbProcess;
        JackNative.SampleRateCallback _cbSampleRate;
        JackNative.BufferSizeCallback _cbBufferSize;
        JackNative.ShutdownCallback _cbShutdown;

        float[][] _inFloat = Array.Empty<float[]>();
        float[][] _outFloat = Array.Empty<float[]>();
        Vector2[] _gameMixBuf = Array.Empty<Vector2>();

        Action<float[][], int, float[][], int, int> _duplexProcess;
        bool _hasOutputBuffers;
        bool _activated;
        int _streaming;
        int _resetRequested;
        int _latenciesChanged;
        int _rateChanged;
        int _firstCallback;
        int _bufferSize;
        int _inputLatency;
        int _outputLatency;
        double _sampleRate = 48000.0;

        public bool Running => Volatile.Read(ref _streaming) != 0;
        public string ActiveInputDevice { get; private set; } = "";
        public string ActiveOutputDevice { get; private set; } = "";
        public string ActiveChannelId { get; private set; } = "0";
        public string ActiveOutputChannelId { get; private set; } = "";
        public bool HasOutputBuffers => _hasOutputBuffers;
        public AsioChannelDesc[] InputChannels { get; private set; } = Array.Empty<AsioChannelDesc>();
        public AsioChannelDesc[] OutputChannels { get; private set; } = Array.Empty<AsioChannelDesc>();
        public int BufferSize => Volatile.Read(ref _bufferSize);
        public int InputLatencyFrames => Volatile.Read(ref _inputLatency);
        public int OutputLatencyFrames => Volatile.Read(ref _outputLatency);
        public double SampleRate => Volatile.Read(ref _sampleRate);
        public long DroppedFrames => _ring.Dropped;
        public long GameUnderruns => _gameOutRing?.Underruns ?? 0;
        public double GameOutputLatencySeconds => OutputLatencySeconds + (_gameOutRing?.LatencySeconds ?? 0);

        public double InputLatencySeconds
        {
            get
            {
                double sr = SampleRate;
                return sr > 0 ? InputLatencyFrames / sr : 0.0;
            }
        }

        public double OutputLatencySeconds
        {
            get
            {
                double sr = SampleRate;
                return sr > 0 ? OutputLatencyFrames / sr : 0.0;
            }
        }

        // ---------------------------------------------------------------- pure port grouping helpers

        public static readonly int[] StandardBufferSizes = { 32, 64, 128, 256, 512, 1024, 0 };
        public static readonly int[] StandardSampleRates = { 44100, 48000, 88200, 96000, 176400, 192000, 0 };

        /// <summary>Builds the PIPEWIRE_LATENCY override ("buf/rate"), or null when both settings are Auto (0).</summary>
        public static string BuildPipeWireLatencySpec(int preferredBufferSize, int preferredSampleRate)
        {
            if (preferredBufferSize <= 0 && preferredSampleRate <= 0) return null;
            int buf = preferredBufferSize > 0 ? preferredBufferSize : 128;
            int rate = preferredSampleRate > 0 ? preferredSampleRate : 48000;
            return $"{buf}/{rate}";
        }

        /// <summary>Groups full JACK port names ("client:port") by client name, preserving port order.</summary>
        public static List<JackDeviceGroup> GroupPorts(IEnumerable<string> portNames)
        {
            var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            if (portNames != null)
            {
                foreach (string full in portNames)
                {
                    if (string.IsNullOrWhiteSpace(full)) continue;
                    int colon = full.IndexOf(':');
                    string client = colon > 0 ? full.Substring(0, colon) : full;
                    if (!map.TryGetValue(client, out var list))
                    {
                        list = new List<string>();
                        map[client] = list;
                    }
                    list.Add(full);
                }
            }
            return map
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new JackDeviceGroup(kv.Key, kv.Value.ToArray()))
                .ToList();
        }

        /// <summary>Builds channel descriptors from a grouped JACK device so AsioChannelChoice works identically.</summary>
        public static AsioChannelDesc[] BuildChannelDescs(JackDeviceGroup group, bool isInput)
        {
            if (group.Ports == null || group.Ports.Length == 0) return Array.Empty<AsioChannelDesc>();
            var descs = new AsioChannelDesc[group.Ports.Length];
            for (int i = 0; i < group.Ports.Length; i++)
            {
                string full = group.Ports[i];
                int colon = full.IndexOf(':');
                string label = colon >= 0 && colon + 1 < full.Length ? full.Substring(colon + 1) : full;
                descs[i] = new AsioChannelDesc(i, isInput, label, AsioSampleType.Float32LSB, 0);
            }
            return descs;
        }

        static JackDeviceGroup[] ProbeDevices(ulong flags)
        {
            if (!IsSupported) return Array.Empty<JackDeviceGroup>();
            IntPtr probe = JackNative.ClientOpen("GuitarProGamerProbe", JackNative.JackNoStartServer, out _);
            if (probe == IntPtr.Zero) return Array.Empty<JackDeviceGroup>();
            try
            {
                var ports = JackNative.GetPorts(probe, null, JackNative.DefaultAudioType, flags);
                return GroupPorts(ports).ToArray();
            }
            finally
            {
                JackNative.ClientClose(probe);
            }
        }

        // Physical JACK output ports are hardware capture inputs; physical input ports are playback sinks.
        public static JackDeviceGroup[] ListInputDevices() => ProbeDevices(JackNative.JackPortIsOutput | JackNative.JackPortIsPhysical);
        public static JackDeviceGroup[] ListOutputDevices() => ProbeDevices(JackNative.JackPortIsInput | JackNative.JackPortIsPhysical);

        // ---------------------------------------------------------------- session lifecycle

        public string Start(
            JackConfig config,
            Action<double> onPrepare = null,
            Action<float[][], int, float[][], int, int> duplexProcess = null)
        {
            Stop();
            if (!IsSupported) return "JACK / PipeWire (libjack.so.0) is not available on this system.";
            if (config == null) return "Missing JACK configuration.";

            _ring.Clear();
            _outRing.Clear();
            _resamplePos = 0.0;
            _lastGameFrame = Vector2.Zero;
            _duplexProcess = duplexProcess;
            _resetRequested = 0;
            _latenciesChanged = 0;
            _rateChanged = 0;
            _firstCallback = 0;

            IntPtr client;
            int status;
            string latSpec = BuildPipeWireLatencySpec(config.PreferredBufferSize, config.PreferredSampleRate);
            string prevPwLatency = JackNative.GetNativeEnv("PIPEWIRE_LATENCY");
            try
            {
                if (latSpec != null) JackNative.SetNativeEnv("PIPEWIRE_LATENCY", latSpec);
                client = JackNative.ClientOpen("GuitarProGamer", JackNative.JackNoStartServer, out status);
            }
            finally
            {
                if (latSpec != null) JackNative.SetNativeEnv("PIPEWIRE_LATENCY", prevPwLatency);
            }
            if (client == IntPtr.Zero)
                return $"Could not connect to JACK / PipeWire server (status {status}).";
            _client = client;

            try
            {
                double rate = JackNative.GetSampleRate(client);
                int bufSize = (int)JackNative.GetBufferSize(client);
                if (config.PreferredBufferSize > 0 && bufSize != config.PreferredBufferSize)
                {
                    // Fallback for classic JACK2 (jackd), where PIPEWIRE_LATENCY is ignored.
                    if (JackNative.SetBufferSize(client, (uint)config.PreferredBufferSize) == 0)
                        bufSize = (int)JackNative.GetBufferSize(client);
                }
                if (rate <= 0) rate = 48000.0;
                if (bufSize <= 0) bufSize = 128;
                Volatile.Write(ref _sampleRate, rate);
                Volatile.Write(ref _bufferSize, bufSize);

                var inGroups = GroupPorts(JackNative.GetPorts(client, null, JackNative.DefaultAudioType,
                    JackNative.JackPortIsOutput | JackNative.JackPortIsPhysical));
                if (inGroups.Count == 0)
                    return "No JACK physical input ports found.";

                var inGroup = PickGroup(inGroups, config.InputDevice);
                var inDescs = BuildChannelDescs(inGroup, true);
                var inChoice = AsioChannelChoice.Resolve(inDescs, config.InputChannelSpec);
                int[] activeInputs = inChoice.IsStereo ? new[] { inChoice.Left, inChoice.Right } : new[] { inChoice.Left };

                JackDeviceGroup outGroup = default;
                AsioChannelDesc[] outDescs = Array.Empty<AsioChannelDesc>();
                int[] activeOutputs = Array.Empty<int>();
                string outChoiceId = "";
                if (config.EnableOutput)
                {
                    var outGroups = GroupPorts(JackNative.GetPorts(client, null, JackNative.DefaultAudioType,
                        JackNative.JackPortIsInput | JackNative.JackPortIsPhysical));
                    if (outGroups.Count > 0)
                    {
                        outGroup = PickGroup(outGroups, config.OutputDevice);
                        outDescs = BuildChannelDescs(outGroup, false);
                        var outChoice = AsioChannelChoice.ResolveOutput(outDescs, config.OutputChannelSpec);
                        activeOutputs = outChoice.IsStereo ? new[] { outChoice.Left, outChoice.Right } : new[] { outChoice.Left };
                        outChoiceId = outChoice.Id;
                    }
                }

                int scratchLen = Math.Max(bufSize, 4096);
                _inFloat = new float[activeInputs.Length][];
                for (int i = 0; i < activeInputs.Length; i++) _inFloat[i] = new float[scratchLen];
                // Always allocate 2 output scratch channels so duplexProcess gets stereo buffers cleanly.
                _outFloat = new[] { new float[scratchLen], new float[scratchLen] };
                _gameMixBuf = new Vector2[scratchLen];
                _gameOutRing = new AsioGameQueue(rate, bufSize);

                _inPorts = new IntPtr[activeInputs.Length];
                for (int i = 0; i < activeInputs.Length; i++)
                {
                    string pname = i == 0 ? "guitar_in_L" : "guitar_in_R";
                    _inPorts[i] = JackNative.PortRegister(client, pname, JackNative.JackPortIsInput);
                    if (_inPorts[i] == IntPtr.Zero) return $"Could not register JACK port '{pname}'.";
                }

                _outPorts = new IntPtr[activeOutputs.Length];
                for (int i = 0; i < activeOutputs.Length; i++)
                {
                    string pname = i == 0 ? "out_L" : "out_R";
                    _outPorts[i] = JackNative.PortRegister(client, pname, JackNative.JackPortIsOutput);
                    if (_outPorts[i] == IntPtr.Zero) return $"Could not register JACK port '{pname}'.";
                }

                _hasOutputBuffers = _outPorts.Length > 0;
                onPrepare?.Invoke(rate);

                _cbProcess = OnProcess;
                _cbSampleRate = OnSampleRateChanged;
                _cbBufferSize = OnBufferSizeChanged;
                _cbShutdown = OnShutdown;

                JackNative.SetProcessCallback(client, _cbProcess, IntPtr.Zero);
                JackNative.SetSampleRateCallback(client, _cbSampleRate, IntPtr.Zero);
                JackNative.SetBufferSizeCallback(client, _cbBufferSize, IntPtr.Zero);
                JackNative.OnShutdown(client, _cbShutdown, IntPtr.Zero);

                Volatile.Write(ref _streaming, 1);
                if (JackNative.Activate(client) != 0)
                {
                    Volatile.Write(ref _streaming, 0);
                    return "Could not activate JACK client.";
                }
                _activated = true;

                // Connect physical capture ports -> client inputs
                var srcs = new List<string>();
                for (int i = 0; i < activeInputs.Length; i++)
                {
                    string src = inGroup.Ports[activeInputs[i]];
                    string dst = JackNative.PortName(_inPorts[i]);
                    if (JackNative.Connect(client, src, dst) == 0) srcs.Add(src);
                    else GD.PushWarning($"[jack] failed connecting '{src}' -> '{dst}'");
                }
                _connectedSrcs = srcs.ToArray();

                // Connect client outputs -> physical playback ports
                var dsts = new List<string>();
                for (int i = 0; i < activeOutputs.Length; i++)
                {
                    string src = JackNative.PortName(_outPorts[i]);
                    string dst = outGroup.Ports[activeOutputs[i]];
                    if (JackNative.Connect(client, src, dst) == 0) dsts.Add(dst);
                    else GD.PushWarning($"[jack] failed connecting '{src}' -> '{dst}'");
                }
                _connectedDsts = dsts.ToArray();

                ActiveInputDevice = inGroup.Name;
                ActiveOutputDevice = _hasOutputBuffers ? outGroup.Name : "";
                ActiveChannelId = inChoice.Id;
                ActiveOutputChannelId = outChoiceId;
                InputChannels = inDescs;
                OutputChannels = outDescs;

                QueryLatencies();

                if (!_gcModeChanged)
                {
                    _prevGcMode = GCSettings.LatencyMode;
                    GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
                    _gcModeChanged = true;
                }
                return "";
            }
            catch (Exception ex)
            {
                Stop();
                return ex.Message;
            }
        }

        static JackDeviceGroup PickGroup(List<JackDeviceGroup> groups, string wanted)
        {
            if (!string.IsNullOrWhiteSpace(wanted))
            {
                var exact = groups.FirstOrDefault(g => string.Equals(g.Name, wanted, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(exact.Name)) return exact;
            }
            var preferred = groups.FirstOrDefault(g =>
                g.Name.Contains("Scarlett", StringComparison.OrdinalIgnoreCase) ||
                g.Name.Contains("Focusrite", StringComparison.OrdinalIgnoreCase) ||
                g.Name.Contains("Hercules", StringComparison.OrdinalIgnoreCase) ||
                g.Name.Contains("Rocksmith", StringComparison.OrdinalIgnoreCase));
            return !string.IsNullOrEmpty(preferred.Name) ? preferred : groups[0];
        }

        void QueryLatencies()
        {
            IntPtr client = _client;
            if (client == IntPtr.Zero) return;
            int buf = Math.Max(BufferSize, 0);
            int inLat = 0;
            if (_inPorts.Length > 0 && _inPorts[0] != IntPtr.Zero)
            {
                JackNative.PortGetLatencyRange(_inPorts[0], JackNative.CaptureLatencyMode, out var r);
                inLat = (int)Math.Max(r.Max, r.Min);
            }
            int outLat = 0;
            if (_outPorts.Length > 0 && _outPorts[0] != IntPtr.Zero)
            {
                JackNative.PortGetLatencyRange(_outPorts[0], JackNative.PlaybackLatencyMode, out var r);
                outLat = (int)Math.Max(r.Max, r.Min);
            }
            Volatile.Write(ref _inputLatency, inLat > 0 ? inLat : buf);
            Volatile.Write(ref _outputLatency, outLat > 0 ? outLat : buf);
        }

        // ---------------------------------------------------------------- real-time JACK callbacks

        int OnProcess(uint nframes, IntPtr arg)
        {
            if (Volatile.Read(ref _streaming) == 0 || nframes == 0) return 0;
            int n = (int)nframes;
            if (n != Volatile.Read(ref _bufferSize))
            {
                Volatile.Write(ref _bufferSize, n);
                Volatile.Write(ref _latenciesChanged, 1);
            }
            if (Interlocked.Exchange(ref _firstCallback, 1) == 0)
                Volatile.Write(ref _latenciesChanged, 1);
            int inCount = _inPorts.Length;
            int outCount = _outPorts.Length;
            if (_inFloat.Length == 0 || n > _inFloat[0].Length || n > _outFloat[0].Length)
            {
                Volatile.Write(ref _resetRequested, 1);
                return 0;
            }

            // Copy inputs from JACK buffers (zero allocation)
            for (int c = 0; c < inCount; c++)
            {
                IntPtr ptr = JackNative.PortGetBuffer(_inPorts[c], nframes);
                if (ptr != IntPtr.Zero) Marshal.Copy(ptr, _inFloat[c], 0, n);
                else Array.Clear(_inFloat[c], 0, n);
            }
            if (inCount >= 2) _ring.WriteStereo(_inFloat[0], _inFloat[1], n);
            else _ring.WriteMono(_inFloat[0], n);

            // Process guitar amp / VST3 chain
            var proc = _duplexProcess;
            if (proc != null)
            {
                proc(_inFloat, inCount, _outFloat, _outFloat.Length, n);
            }
            else
            {
                Array.Copy(_inFloat[0], _outFloat[0], n);
                Array.Copy(inCount >= 2 ? _inFloat[1] : _inFloat[0], _outFloat[1], n);
            }

            _outRing.WriteStereo(_outFloat[0], _outFloat[1], n);

            // Mix Godot backing/clicks/guide from drift-compensated queue
            if (outCount > 0)
            {
                var q = _gameOutRing;
                int mixed = q != null ? q.Read(_gameMixBuf, n) : 0;
                int m = Math.Min(mixed, n);
                for (int i = 0; i < m; i++)
                {
                    float l = _outFloat[0][i] + _gameMixBuf[i].X;
                    float r = _outFloat[1][i] + _gameMixBuf[i].Y;
                    _outFloat[0][i] = l > 1f ? 1f : (l < -1f ? -1f : l);
                    _outFloat[1][i] = r > 1f ? 1f : (r < -1f ? -1f : r);
                }
                for (int c = 0; c < outCount; c++)
                {
                    IntPtr ptr = JackNative.PortGetBuffer(_outPorts[c], nframes);
                    if (ptr != IntPtr.Zero)
                        Marshal.Copy(_outFloat[Math.Min(c, 1)], 0, ptr, n);
                }
            }
            return 0;
        }

        int OnSampleRateChanged(uint nframes, IntPtr arg)
        {
            double prev = Volatile.Read(ref _sampleRate);
            if (nframes > 0 && Math.Abs(nframes - prev) > 1.0)
            {
                // PipeWire switches the graph sample rate asynchronously after jack_connect.
                // Handle it in-place rather than tearing down the client (which would revert the graph rate and loop).
                Volatile.Write(ref _sampleRate, nframes);
                Volatile.Write(ref _rateChanged, 1);
                Volatile.Write(ref _latenciesChanged, 1);
            }
            return 0;
        }

        int OnBufferSizeChanged(uint nframes, IntPtr arg)
        {
            if (nframes > 0)
            {
                Volatile.Write(ref _bufferSize, (int)nframes);
                Volatile.Write(ref _latenciesChanged, 1);
            }
            return 0;
        }

        void OnShutdown(IntPtr arg)
        {
            Volatile.Write(ref _streaming, 0);
            Volatile.Write(ref _resetRequested, 1);
        }

        // ---------------------------------------------------------------- Godot main-thread bridge

        public int ReadInput(Vector2[] dst) => _ring.Read(dst, dst?.Length ?? 0);
        public int ReadOutput(Vector2[] dst) => _outRing.Read(dst, dst?.Length ?? 0);

        public void WriteGameAudio(Vector2[] frames, int count, double srcRate)
        {
            var queue = _gameOutRing;
            if (frames == null || count <= 0 || queue == null || !Running) return;
            double dstRate = SampleRate;
            if (dstRate <= 0) return;
            if (srcRate <= 0) srcRate = dstRate;

            int avail = queue.Available;
            int targetFill = queue.TargetFill;
            int maxFill = queue.MaxFill;
            if (avail >= maxFill)
            {
                _lastGameFrame = frames[count - 1];
                _resamplePos = 0.0;
                return;
            }

            double errRatio = (avail - targetFill) / (double)Math.Max(targetFill, 1);
            double driftCorr = queue.Primed ? Math.Clamp(errRatio * 0.0015, -0.003, 0.003) : 0.0;
            int room = maxFill - avail;

            if (Math.Abs(srcRate - dstRate) < 1.0 && Math.Abs(driftCorr) < 1e-5)
            {
                int toWrite = Math.Min(count, room);
                if (toWrite < count)
                {
                    int offset = count - toWrite;
                    while (toWrite > 0)
                    {
                        int chunk = Math.Min(toWrite, _resampleScratch.Length);
                        Array.Copy(frames, offset, _resampleScratch, 0, chunk);
                        queue.WriteStereo(_resampleScratch, chunk);
                        offset += chunk;
                        toWrite -= chunk;
                    }
                }
                else
                {
                    queue.WriteStereo(frames, toWrite);
                }
                _lastGameFrame = frames[count - 1];
                _resamplePos = 0.0;
                return;
            }

            double step = (srcRate / dstRate) * (1.0 + driftCorr);
            double pos = _resamplePos;
            int maxOut = _resampleScratch.Length;
            int outN = 0;
            while (pos < count - 1 && room > 0)
            {
                int idx = pos < 0.0 ? -1 : (int)pos;
                float frac = (float)(pos - idx);
                Vector2 a = idx < 0 ? _lastGameFrame : frames[idx];
                Vector2 b = frames[idx + 1];
                _resampleScratch[outN++] = new Vector2(a.X + (b.X - a.X) * frac, a.Y + (b.Y - a.Y) * frac);
                pos += step;
                if (outN == maxOut)
                {
                    int w = Math.Min(outN, room);
                    queue.WriteStereo(_resampleScratch, w);
                    room -= w;
                    outN = 0;
                }
            }
            if (outN > 0 && room > 0)
            {
                int w = Math.Min(outN, room);
                queue.WriteStereo(_resampleScratch, w);
            }
            _resamplePos = pos - count;
            if (_resamplePos < -1.0) _resamplePos = -1.0;
            _lastGameFrame = frames[count - 1];
        }

        public bool ConsumeResetRequest() => Interlocked.Exchange(ref _resetRequested, 0) != 0;

        public bool ConsumeSampleRateChange(out double newRate)
        {
            if (Interlocked.Exchange(ref _rateChanged, 0) == 0)
            {
                newRate = SampleRate;
                return false;
            }
            newRate = SampleRate;
            _gameOutRing = new AsioGameQueue(newRate, Math.Max(BufferSize, 64));
            _resamplePos = 0.0;
            return true;
        }

        public void RefreshLatenciesIfNeeded()
        {
            if (Interlocked.Exchange(ref _latenciesChanged, 0) == 0) return;
            QueryLatencies();
        }

        public void Stop()
        {
            Volatile.Write(ref _streaming, 0);
            IntPtr client = _client;
            _client = IntPtr.Zero;
            if (client != IntPtr.Zero)
            {
                if (_activated)
                {
                    try { JackNative.Deactivate(client); } catch { }
                    _activated = false;
                }
                foreach (var p in _inPorts)
                    if (p != IntPtr.Zero) { try { JackNative.PortUnregister(client, p); } catch { } }
                foreach (var p in _outPorts)
                    if (p != IntPtr.Zero) { try { JackNative.PortUnregister(client, p); } catch { } }
                try { JackNative.ClientClose(client); } catch { }
            }
            _inPorts = Array.Empty<IntPtr>();
            _outPorts = Array.Empty<IntPtr>();
            _connectedSrcs = Array.Empty<string>();
            _connectedDsts = Array.Empty<string>();
            _cbProcess = null;
            _cbSampleRate = null;
            _cbBufferSize = null;
            _cbShutdown = null;
            _duplexProcess = null;
            _hasOutputBuffers = false;
            _ring.Clear();
            _outRing.Clear();
            _resamplePos = 0.0;
            _lastGameFrame = Vector2.Zero;
            if (_gcModeChanged)
            {
                GCSettings.LatencyMode = _prevGcMode;
                _gcModeChanged = false;
            }
        }

        public void Dispose() => Stop();
    }
}
