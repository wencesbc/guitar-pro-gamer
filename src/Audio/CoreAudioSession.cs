using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using Godot;

namespace GuitarProGamer
{
    public readonly record struct CoreAudioDeviceInfo(uint Id, string Name, string Uid, int InputChannels, int OutputChannels);
    public readonly record struct CoreAudioChannelLoc(int BufferIndex, int ChannelInBuffer, int BufferChannels);

    public sealed class CoreAudioConfig
    {
        public string InputDevice = "";
        public string InputChannelSpec = "0";
        public string OutputDevice = "";
        public string OutputChannelSpec = "0+1";
        public bool EnableOutput = true;
        public int PreferredBufferSize = 128;
        public int PreferredSampleRate = 48000;
    }

    /// <summary>Full-duplex real-time macOS CoreAudio HAL session (equivalent to AsioSession on Windows).</summary>
    public sealed class CoreAudioSession : IDisposable, IDuplexSession
    {
        public static bool IsSupported => CoreAudioNative.IsSupported;

        public static readonly int[] StandardBufferSizes = { 32, 64, 128, 256, 512, 1024, 0 };
        public static readonly int[] StandardSampleRates = { 44100, 48000, 88200, 96000, 176400, 192000, 0 };

        readonly AsioRingBuffer _ring = new(32768);
        readonly AsioRingBuffer _outRing = new(32768);
        CoreAudioInputBridge _bridge;
        double _inputRate;
        int _inputBlock;
        volatile AsioGameQueue _gameOutRing;
        readonly Vector2[] _resampleScratch = new Vector2[8192];
        double _resamplePos;
        Vector2 _lastGameFrame;
        GCLatencyMode _prevGcMode;
        bool _gcModeChanged;

        uint _inDeviceId;
        uint _outDeviceId;
        bool _sameDevice;
        IntPtr _duplexIoProcId;
        IntPtr _inIoProcId;
        IntPtr _outIoProcId;

        // Keep strong references to native callbacks until after DestroyIOProcId / RemovePropertyListener.
        CoreAudioNative.DeviceIOProc _cbDuplex;
        CoreAudioNative.DeviceIOProc _cbInput;
        CoreAudioNative.DeviceIOProc _cbOutput;
        CoreAudioNative.PropertyListenerProc _cbPropListener;
        readonly List<(uint objId, AudioObjectPropertyAddress addr)> _listeners = new();

        CoreAudioChannelLoc[] _inMap = Array.Empty<CoreAudioChannelLoc>();
        CoreAudioChannelLoc[] _outMap = Array.Empty<CoreAudioChannelLoc>();
        int[] _activeInputs = Array.Empty<int>();
        int[] _activeOutputs = Array.Empty<int>();

        float[][] _inFloat = Array.Empty<float[]>();
        float[][] _outFloat = Array.Empty<float[]>();
        float[] _interleavedInScratch = Array.Empty<float>();
        float[] _interleavedOutScratch = Array.Empty<float>();
        float[] _zeroScratch = Array.Empty<float>();
        float[][] _monitorInput = Array.Empty<float[]>();
        Vector2[] _gameMixBuf = Array.Empty<Vector2>();

        Action<float[][], int, float[][], int, int> _duplexProcess;
        bool _hasOutputBuffers;
        int _streaming;
        int _resetRequested;
        int _latenciesChanged;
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

        // ---------------------------------------------------------------- pure helpers (unit tested cross-platform)

        /// <summary>Maps logical 0-based channel indices to (BufferIndex, ChannelInBuffer, BufferChannels) across interleaved or non-interleaved AudioBufferLists.</summary>
        public static CoreAudioChannelLoc[] BuildChannelMap(int[] bufferChannelCounts)
        {
            if (bufferChannelCounts == null || bufferChannelCounts.Length == 0)
                return Array.Empty<CoreAudioChannelLoc>();
            var list = new List<CoreAudioChannelLoc>();
            for (int b = 0; b < bufferChannelCounts.Length; b++)
            {
                int chs = bufferChannelCounts[b];
                if (chs <= 0) continue;
                for (int c = 0; c < chs; c++)
                    list.Add(new CoreAudioChannelLoc(b, c, chs));
            }
            return list.ToArray();
        }

        /// <summary>Builds channel descriptors for a CoreAudio device so AsioChannelChoice works identically.</summary>
        public static AsioChannelDesc[] BuildChannelDescs(int count, bool isInput, Func<int, string> nameProvider = null)
        {
            if (count <= 0) return Array.Empty<AsioChannelDesc>();
            var descs = new AsioChannelDesc[count];
            string prefix = isInput ? "In" : "Out";
            for (int i = 0; i < count; i++)
            {
                string custom = nameProvider?.Invoke(i);
                string label = !string.IsNullOrWhiteSpace(custom) ? custom : $"{prefix} {i + 1}";
                descs[i] = new AsioChannelDesc(i, isInput, label, AsioSampleType.Float32LSB, 0);
            }
            return descs;
        }

        /// <summary>Selects the requested sample rate if supported by any hardware range, otherwise keeps the current rate.</summary>
        public static double PickSupportedSampleRate(double[] rangePairs, double preferred, double current)
        {
            if (preferred <= 0 || rangePairs == null || rangePairs.Length < 2) return current > 0 ? current : 48000.0;
            for (int i = 0; i + 1 < rangePairs.Length; i += 2)
            {
                double lo = rangePairs[i];
                double hi = rangePairs[i + 1];
                if (preferred >= lo - 0.5 && preferred <= hi + 0.5) return preferred;
            }
            return current > 0 ? current : 48000.0;
        }

        /// <summary>Clamps a preferred buffer frame size into a hardware range (returns current when preferred &lt;= 0).</summary>
        public static int ClampBufferSize(int preferred, double minFrames, double maxFrames, int current)
        {
            if (preferred <= 0) return current > 0 ? current : 128;
            int lo = minFrames >= 16 ? (int)Math.Ceiling(minFrames) : 16;
            int hi = maxFrames >= lo ? (int)Math.Floor(maxFrames) : Math.Max(lo, preferred);
            return Math.Clamp(preferred, lo, hi);
        }

        /// <summary>Deinterleaves a single channel out of an interleaved float buffer.</summary>
        public static void DeinterleaveChannel(float[] interleaved, int channelOffset, int stride, float[] dst, int frames)
        {
            if (stride <= 1)
            {
                Array.Copy(interleaved, 0, dst, 0, frames);
                return;
            }
            for (int i = 0; i < frames; i++)
                dst[i] = interleaved[i * stride + channelOffset];
        }

        /// <summary>Interleaves a mono or stereo source into target channel offsets of a multi-channel output buffer.</summary>
        public static void InterleaveStereo(float[] srcL, float[] srcR, int chOffsetL, int chOffsetR, int stride, float[] dstInterleaved, int frames)
        {
            Array.Clear(dstInterleaved, 0, frames * stride);
            for (int i = 0; i < frames; i++)
            {
                int baseIdx = i * stride;
                if (chOffsetL >= 0 && chOffsetL < stride) dstInterleaved[baseIdx + chOffsetL] = srcL[i];
                if (chOffsetR >= 0 && chOffsetR < stride) dstInterleaved[baseIdx + chOffsetR] = srcR[i];
            }
        }

        // ---------------------------------------------------------------- device enumeration

        public static CoreAudioDeviceInfo[] ListAllDevices()
        {
            if (!IsSupported) return Array.Empty<CoreAudioDeviceInfo>();
            var ids = CoreAudioNative.GetUInt32Array(
                CoreAudioNative.SystemObjectId,
                new AudioObjectPropertyAddress(CoreAudioNative.PropDevices, CoreAudioNative.ScopeGlobal));
            var list = new List<CoreAudioDeviceInfo>();
            foreach (uint id in ids)
            {
                if (id == CoreAudioNative.UnknownObjectId) continue;
                int inCh = CoreAudioNative.GetStreamBufferChannels(id, CoreAudioNative.ScopeInput).Sum();
                int outCh = CoreAudioNative.GetStreamBufferChannels(id, CoreAudioNative.ScopeOutput).Sum();
                if (inCh <= 0 && outCh <= 0) continue;
                string name = CoreAudioNative.GetCFString(id, new AudioObjectPropertyAddress(CoreAudioNative.PropObjectName, CoreAudioNative.ScopeGlobal));
                if (string.IsNullOrWhiteSpace(name)) name = $"CoreAudio Device {id}";
                string uid = CoreAudioNative.GetCFString(id, new AudioObjectPropertyAddress(CoreAudioNative.PropDeviceUid, CoreAudioNative.ScopeGlobal));
                list.Add(new CoreAudioDeviceInfo(id, name, uid, inCh, outCh));
            }
            return list.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        public static CoreAudioDeviceInfo[] ListInputDevices() => ListAllDevices().Where(d => d.InputChannels > 0).ToArray();
        public static CoreAudioDeviceInfo[] ListOutputDevices() => ListAllDevices().Where(d => d.OutputChannels > 0).ToArray();

        static uint GetDefaultDeviceId(uint propSelector)
        {
            return CoreAudioNative.TryGetUInt32(
                CoreAudioNative.SystemObjectId,
                new AudioObjectPropertyAddress(propSelector, CoreAudioNative.ScopeGlobal),
                out uint id) ? id : CoreAudioNative.UnknownObjectId;
        }

        // ---------------------------------------------------------------- session lifecycle

        public string Start(
            CoreAudioConfig config,
            Action<double> onPrepare = null,
            Action<float[][], int, float[][], int, int> duplexProcess = null)
        {
            Stop();
            if (!IsSupported) return "CoreAudio is only available on macOS.";
            if (config == null) return "Missing CoreAudio configuration.";

            _ring.Clear();
            _outRing.Clear();
            _bridge = null;
            _resamplePos = 0.0;
            _lastGameFrame = Vector2.Zero;
            _duplexProcess = duplexProcess;
            _resetRequested = 0;
            _latenciesChanged = 0;

            try
            {
                var all = ListAllDevices();
                var inDevs = all.Where(d => d.InputChannels > 0).ToList();
                if (inDevs.Count == 0) return "No CoreAudio input devices found.";

                uint defaultInId = GetDefaultDeviceId(CoreAudioNative.PropDefaultInputDevice);
                var inDev = PickDevice(inDevs, config.InputDevice, defaultInId);
                _inDeviceId = inDev.Id;

                CoreAudioDeviceInfo outDev = default;
                bool wantOut = config.EnableOutput;
                if (wantOut)
                {
                    var outDevs = all.Where(d => d.OutputChannels > 0).ToList();
                    if (outDevs.Count > 0)
                    {
                        uint defaultOutId = GetDefaultDeviceId(CoreAudioNative.PropDefaultOutputDevice);
                        outDev = PickDevice(outDevs, config.OutputDevice, defaultOutId);
                        _outDeviceId = outDev.Id;
                    }
                    else
                    {
                        wantOut = false;
                        _outDeviceId = CoreAudioNative.UnknownObjectId;
                    }
                }
                else _outDeviceId = CoreAudioNative.UnknownObjectId;

                _sameDevice = wantOut && _inDeviceId == _outDeviceId;

                // Apply preferred sample rate & buffer frame size on hardware device(s)
                _inputRate = NegotiateSampleRate(_inDeviceId, config.PreferredSampleRate);
                _inputBlock = NegotiateBufferSize(_inDeviceId, CoreAudioNative.ScopeInput, config.PreferredBufferSize);
                double rate = _inputRate;
                int bufSize = _inputBlock;
                if (wantOut && !_sameDevice)
                {
                    rate = NegotiateSampleRate(_outDeviceId, config.PreferredSampleRate);
                    bufSize = NegotiateBufferSize(_outDeviceId, CoreAudioNative.ScopeOutput, config.PreferredBufferSize);
                }
                if (!double.IsFinite(rate) || !double.IsFinite(_inputRate) ||
                    rate < 8000 || _inputRate < 8000 || rate > 768000 || _inputRate > 768000)
                    return "Invalid CoreAudio sample rate.";

                Volatile.Write(ref _sampleRate, rate);
                Volatile.Write(ref _bufferSize, bufSize);

                // Query channel maps from stream configurations
                int[] inBufCounts = CoreAudioNative.GetStreamBufferChannels(_inDeviceId, CoreAudioNative.ScopeInput);
                _inMap = BuildChannelMap(inBufCounts);
                if (_inMap.Length == 0) return $"CoreAudio device '{inDev.Name}' exposes no input channels.";

                var inDescs = BuildChannelDescs(_inMap.Length, true, i => ReadChannelName(_inDeviceId, CoreAudioNative.ScopeInput, i));
                var inChoice = AsioChannelChoice.Resolve(inDescs, config.InputChannelSpec);
                _activeInputs = inChoice.IsStereo ? new[] { inChoice.Left, inChoice.Right } : new[] { inChoice.Left };

                AsioChannelDesc[] outDescs = Array.Empty<AsioChannelDesc>();
                string outChoiceId = "";
                _outMap = Array.Empty<CoreAudioChannelLoc>();
                _activeOutputs = Array.Empty<int>();
                if (wantOut)
                {
                    int[] outBufCounts = CoreAudioNative.GetStreamBufferChannels(_outDeviceId, CoreAudioNative.ScopeOutput);
                    _outMap = BuildChannelMap(outBufCounts);
                    if (_outMap.Length > 0)
                    {
                        outDescs = BuildChannelDescs(_outMap.Length, false, i => ReadChannelName(_outDeviceId, CoreAudioNative.ScopeOutput, i));
                        var outChoice = AsioChannelChoice.ResolveOutput(outDescs, config.OutputChannelSpec);
                        _activeOutputs = outChoice.IsStereo ? new[] { outChoice.Left, outChoice.Right } : new[] { outChoice.Left };
                        outChoiceId = outChoice.Id;
                    }
                }

                _hasOutputBuffers = _activeOutputs.Length > 0;
                int scratchLen = Math.Max(Math.Max(_inputBlock, bufSize) * 4, 4096);
                int maxInStride = _inMap.Max(m => m.BufferChannels);
                int maxOutStride = _outMap.Length > 0 ? _outMap.Max(m => m.BufferChannels) : 2;
                _inFloat = new float[_activeInputs.Length][];
                for (int i = 0; i < _activeInputs.Length; i++) _inFloat[i] = new float[scratchLen];
                _outFloat = new[] { new float[scratchLen], new float[scratchLen] };
                _interleavedInScratch = new float[scratchLen * Math.Max(maxInStride, 2)];
                _interleavedOutScratch = new float[scratchLen * Math.Max(maxOutStride, 2)];
                _zeroScratch = new float[scratchLen * Math.Max(maxOutStride, 2)];
                if (_hasOutputBuffers && !_sameDevice)
                {
                    _bridge = new CoreAudioInputBridge(_inputRate, rate, _inputBlock, bufSize, scratchLen);
                    _monitorInput = new float[_activeInputs.Length][];
                    for (int i = 0; i < _monitorInput.Length; i++) _monitorInput[i] = new float[scratchLen];
                }
                _gameMixBuf = new Vector2[scratchLen];
                _gameOutRing = new AsioGameQueue(rate, bufSize);

                onPrepare?.Invoke(rate);

                // Register device property listeners before starting streams
                _cbPropListener = OnPropertyChanged;
                RegisterListeners(_inDeviceId, CoreAudioNative.ScopeInput);
                if (_hasOutputBuffers && !_sameDevice)
                    RegisterListeners(_outDeviceId, CoreAudioNative.ScopeOutput);

                Volatile.Write(ref _streaming, 1);

                if (_sameDevice && _hasOutputBuffers)
                {
                    _cbDuplex = OnDuplexIO;
                    int st = CoreAudioNative.CreateIOProcId(_inDeviceId, _cbDuplex, out _duplexIoProcId);
                    if (st != 0 || _duplexIoProcId == IntPtr.Zero)
                    {
                        Stop();
                        return $"AudioDeviceCreateIOProcID failed ({st}).";
                    }
                    st = CoreAudioNative.DeviceStart(_inDeviceId, _duplexIoProcId);
                    if (st != 0)
                    {
                        Stop();
                        return $"AudioDeviceStart failed ({st}).";
                    }
                }
                else
                {
                    _cbInput = OnSplitInputIO;
                    int st = CoreAudioNative.CreateIOProcId(_inDeviceId, _cbInput, out _inIoProcId);
                    if (st != 0 || _inIoProcId == IntPtr.Zero)
                    {
                        Stop();
                        return $"AudioDeviceCreateIOProcID (input) failed ({st}).";
                    }
                    st = CoreAudioNative.DeviceStart(_inDeviceId, _inIoProcId);
                    if (st != 0)
                    {
                        Stop();
                        return $"AudioDeviceStart (input) failed ({st}).";
                    }

                    if (_hasOutputBuffers)
                    {
                        _cbOutput = OnSplitOutputIO;
                        st = CoreAudioNative.CreateIOProcId(_outDeviceId, _cbOutput, out _outIoProcId);
                        if (st != 0 || _outIoProcId == IntPtr.Zero)
                        {
                            Stop();
                            return $"AudioDeviceCreateIOProcID (output) failed ({st}).";
                        }
                        st = CoreAudioNative.DeviceStart(_outDeviceId, _outIoProcId);
                        if (st != 0)
                        {
                            Stop();
                            return $"AudioDeviceStart (output) failed ({st}).";
                        }
                    }
                }

                ActiveInputDevice = inDev.Name;
                ActiveOutputDevice = _hasOutputBuffers ? outDev.Name : "";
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

        static CoreAudioDeviceInfo PickDevice(List<CoreAudioDeviceInfo> devices, string wanted, uint defaultId)
        {
            if (!string.IsNullOrWhiteSpace(wanted))
            {
                var exact = devices.FirstOrDefault(d => string.Equals(d.Name, wanted, StringComparison.OrdinalIgnoreCase));
                if (exact.Id != 0) return exact;
            }
            var preferred = devices.FirstOrDefault(d =>
                d.Name.Contains("Scarlett", StringComparison.OrdinalIgnoreCase) ||
                d.Name.Contains("Focusrite", StringComparison.OrdinalIgnoreCase) ||
                d.Name.Contains("Audient", StringComparison.OrdinalIgnoreCase) ||
                d.Name.Contains("Volt", StringComparison.OrdinalIgnoreCase) ||
                d.Name.Contains("Hercules", StringComparison.OrdinalIgnoreCase) ||
                d.Name.Contains("Rocksmith", StringComparison.OrdinalIgnoreCase));
            if (preferred.Id != 0) return preferred;
            if (defaultId != CoreAudioNative.UnknownObjectId)
            {
                var def = devices.FirstOrDefault(d => d.Id == defaultId);
                if (def.Id != 0) return def;
            }
            return devices[0];
        }

        static string ReadChannelName(uint deviceId, uint scope, int zeroBasedChannel)
        {
            var addr = new AudioObjectPropertyAddress(CoreAudioNative.PropElementName, scope, (uint)(zeroBasedChannel + 1));
            return CoreAudioNative.HasProperty(deviceId, addr) ? CoreAudioNative.GetCFString(deviceId, addr) : "";
        }

        static double NegotiateSampleRate(uint deviceId, int preferredRate)
        {
            var rateAddr = new AudioObjectPropertyAddress(CoreAudioNative.PropNominalSampleRate, CoreAudioNative.ScopeGlobal);
            CoreAudioNative.TryGetDouble(deviceId, rateAddr, out double cur);
            if (preferredRate <= 0) return cur > 0 ? cur : 48000.0;

            var ranges = CoreAudioNative.GetValueRanges(deviceId,
                new AudioObjectPropertyAddress(CoreAudioNative.PropAvailSampleRates, CoreAudioNative.ScopeGlobal));
            double[] pairs = new double[ranges.Length * 2];
            for (int i = 0; i < ranges.Length; i++) { pairs[i * 2] = ranges[i].Minimum; pairs[i * 2 + 1] = ranges[i].Maximum; }
            double target = PickSupportedSampleRate(pairs, preferredRate, cur);

            if (Math.Abs(target - cur) > 1.0 && CoreAudioNative.TrySetDouble(deviceId, rateAddr, target))
            {
                for (int i = 0; i < 15; i++)
                {
                    if (CoreAudioNative.TryGetDouble(deviceId, rateAddr, out double now) && Math.Abs(now - target) <= 1.0)
                        return now;
                    Thread.Sleep(10);
                }
            }
            return CoreAudioNative.TryGetDouble(deviceId, rateAddr, out double finalRate) && finalRate > 0 ? finalRate : (cur > 0 ? cur : 48000.0);
        }

        static int NegotiateBufferSize(uint deviceId, uint scope, int preferredBuf)
        {
            var bufAddr = new AudioObjectPropertyAddress(CoreAudioNative.PropBufferFrameSize, scope);
            CoreAudioNative.TryGetUInt32(deviceId, bufAddr, out uint curU);
            int cur = (int)curU;
            if (preferredBuf <= 0) return cur > 0 ? cur : 128;

            var ranges = CoreAudioNative.GetValueRanges(deviceId,
                new AudioObjectPropertyAddress(CoreAudioNative.PropBufferFrameSizeRange, scope));
            int target = ranges.Length > 0
                ? ClampBufferSize(preferredBuf, ranges[0].Minimum, ranges[0].Maximum, cur)
                : preferredBuf;

            if (target != cur)
                CoreAudioNative.TrySetUInt32(deviceId, bufAddr, (uint)target);

            return CoreAudioNative.TryGetUInt32(deviceId, bufAddr, out uint actual) && actual > 0 ? (int)actual : target;
        }

        void RegisterListeners(uint deviceId, uint scope)
        {
            var addrs = new[]
            {
                new AudioObjectPropertyAddress(CoreAudioNative.PropNominalSampleRate, CoreAudioNative.ScopeGlobal),
                new AudioObjectPropertyAddress(CoreAudioNative.PropBufferFrameSize, scope),
                new AudioObjectPropertyAddress(CoreAudioNative.PropDeviceIsAlive, CoreAudioNative.ScopeGlobal),
            };
            foreach (var addr in addrs)
            {
                if (CoreAudioNative.AddPropertyListener(deviceId, addr, _cbPropListener) == 0)
                    _listeners.Add((deviceId, addr));
            }
        }

        void QueryLatencies()
        {
            int buf = Math.Max(BufferSize, 0);
            int inHw = CoreAudioNative.GetHardwareLatencyFrames(_inDeviceId, CoreAudioNative.ScopeInput);
            int outHw = _hasOutputBuffers ? CoreAudioNative.GetHardwareLatencyFrames(_outDeviceId, CoreAudioNative.ScopeOutput) : 0;
            int capture = (int)Math.Round((inHw + _inputBlock) * SampleRate / _inputRate);
            Volatile.Write(ref _inputLatency, capture + (_bridge?.DelayFrames ?? 0));
            Volatile.Write(ref _outputLatency, _hasOutputBuffers ? outHw + buf : 0);
        }

        // ---------------------------------------------------------------- real-time CoreAudio HAL callbacks

        int OnDuplexIO(uint device, IntPtr now, IntPtr inData, IntPtr inTime, IntPtr outData, IntPtr outTime, IntPtr clientData)
        {
            if (Volatile.Read(ref _streaming) == 0) return 0;
            int n = ReadInputBuffers(inData);
            if (n <= 0)
            {
                ZeroOutputBuffers(outData);
                return 0;
            }
            int inCount = _activeInputs.Length;
            if (inCount >= 2) _ring.WriteStereo(_inFloat[0], _inFloat[1], n);
            else _ring.WriteMono(_inFloat[0], n);

            RunDuplexAndWriteOutput(_inFloat, n, outData);
            return 0;
        }

        int OnSplitInputIO(uint device, IntPtr now, IntPtr inData, IntPtr inTime, IntPtr outData, IntPtr outTime, IntPtr clientData)
        {
            if (Volatile.Read(ref _streaming) == 0) return 0;
            int n = ReadInputBuffers(inData);
            if (n <= 0) return 0;
            if (_bridge != null) _bridge.Push(_inFloat, n, _ring);
            else if (_activeInputs.Length >= 2) _ring.WriteStereo(_inFloat[0], _inFloat[1], n);
            else _ring.WriteMono(_inFloat[0], n);
            return 0;
        }

        int OnSplitOutputIO(uint device, IntPtr now, IntPtr inData, IntPtr inTime, IntPtr outData, IntPtr outTime, IntPtr clientData)
        {
            if (Volatile.Read(ref _streaming) == 0) return 0;
            int n = GetOutputFrameCount(outData);
            if (n <= 0) return 0;
            if (n > _monitorInput[0].Length || n > _outFloat[0].Length)
            {
                ZeroOutputBuffers(outData);
                Volatile.Write(ref _resetRequested, 1);
                return 0;
            }

            _bridge.Pull(_monitorInput, n);
            RunDuplexAndWriteOutput(_monitorInput, n, outData);
            return 0;
        }

        void RunDuplexAndWriteOutput(float[][] input, int n, IntPtr outData)
        {
            var proc = _duplexProcess;
            if (proc != null)
            {
                proc(input, input.Length, _outFloat, _outFloat.Length, n);
            }
            else
            {
                Array.Copy(input[0], _outFloat[0], n);
                Array.Copy(input.Length >= 2 ? input[1] : input[0], _outFloat[1], n);
            }

            _outRing.WriteStereo(_outFloat[0], _outFloat[1], n);

            if (outData != IntPtr.Zero && _activeOutputs.Length > 0)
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
                WriteOutputBuffers(outData, n);
            }
        }

        int ReadInputBuffers(IntPtr inData)
        {
            if (inData == IntPtr.Zero || _activeInputs.Length == 0) return 0;
            int numBufs = Marshal.ReadInt32(inData, 0);
            if (numBufs <= 0) return 0;

            int frames = 0;
            for (int c = 0; c < _activeInputs.Length; c++)
            {
                var loc = _inMap[_activeInputs[c]];
                if (loc.BufferIndex >= numBufs) continue;
                IntPtr entry = IntPtr.Add(inData, CoreAudioNative.BufferListHeaderSize + loc.BufferIndex * CoreAudioNative.BufferStride);
                int chs = Marshal.ReadInt32(entry, 0);
                int byteSize = Marshal.ReadInt32(entry, 4);
                IntPtr dataPtr = Marshal.ReadIntPtr(entry, 8);
                if (chs <= 0 || byteSize <= 0 || dataPtr == IntPtr.Zero) continue;
                int n = byteSize / (4 * chs);
                if (n <= 0) continue;
                if (n > _inFloat[c].Length || n * chs > _interleavedInScratch.Length)
                {
                    Volatile.Write(ref _resetRequested, 1);
                    return 0;
                }
                if (frames == 0) frames = n;
                else n = Math.Min(n, frames);

                if (chs == 1)
                {
                    Marshal.Copy(dataPtr, _inFloat[c], 0, n);
                }
                else
                {
                    Marshal.Copy(dataPtr, _interleavedInScratch, 0, n * chs);
                    DeinterleaveChannel(_interleavedInScratch, Math.Min(loc.ChannelInBuffer, chs - 1), chs, _inFloat[c], n);
                }
            }
            return frames;
        }

        int GetOutputFrameCount(IntPtr outData)
        {
            if (outData == IntPtr.Zero || _activeOutputs.Length == 0) return 0;
            int numBufs = Marshal.ReadInt32(outData, 0);
            var loc = _outMap[_activeOutputs[0]];
            if (loc.BufferIndex >= numBufs) return 0;
            IntPtr entry = IntPtr.Add(outData, CoreAudioNative.BufferListHeaderSize + loc.BufferIndex * CoreAudioNative.BufferStride);
            int chs = Marshal.ReadInt32(entry, 0);
            int byteSize = Marshal.ReadInt32(entry, 4);
            return chs > 0 && byteSize > 0 ? byteSize / (4 * chs) : 0;
        }

        void WriteOutputBuffers(IntPtr outData, int frames)
        {
            if (outData == IntPtr.Zero) return;
            int numBufs = Marshal.ReadInt32(outData, 0);
            if (numBufs <= 0) return;

            var locL = _outMap[_activeOutputs[0]];
            bool hasR = _activeOutputs.Length >= 2;
            var locR = hasR ? _outMap[_activeOutputs[1]] : locL;

            for (int b = 0; b < numBufs; b++)
            {
                IntPtr entry = IntPtr.Add(outData, CoreAudioNative.BufferListHeaderSize + b * CoreAudioNative.BufferStride);
                int chs = Marshal.ReadInt32(entry, 0);
                int byteSize = Marshal.ReadInt32(entry, 4);
                IntPtr dataPtr = Marshal.ReadIntPtr(entry, 8);
                if (chs <= 0 || byteSize <= 0 || dataPtr == IntPtr.Zero) continue;
                int bufFrames = Math.Min(frames, byteSize / (4 * chs));
                if (bufFrames <= 0) continue;

                bool hitL = locL.BufferIndex == b;
                bool hitR = hasR && locR.BufferIndex == b;
                if (!hitL && !hitR)
                {
                    int totalFloats = Math.Min(bufFrames * chs, _zeroScratch.Length);
                    Marshal.Copy(_zeroScratch, 0, dataPtr, totalFloats);
                    continue;
                }

                if (chs == 1)
                {
                    float[] src = hitL ? _outFloat[0] : _outFloat[1];
                    Marshal.Copy(src, 0, dataPtr, bufFrames);
                }
                else
                {
                    if (bufFrames * chs > _interleavedOutScratch.Length) continue;
                    int offL = hitL ? locL.ChannelInBuffer : -1;
                    int offR = hitR ? locR.ChannelInBuffer : -1;
                    InterleaveStereo(_outFloat[0], _outFloat[1], offL, offR, chs, _interleavedOutScratch, bufFrames);
                    Marshal.Copy(_interleavedOutScratch, 0, dataPtr, bufFrames * chs);
                }
            }
        }

        void ZeroOutputBuffers(IntPtr outData)
        {
            if (outData == IntPtr.Zero) return;
            int numBufs = Marshal.ReadInt32(outData, 0);
            for (int b = 0; b < numBufs; b++)
            {
                IntPtr entry = IntPtr.Add(outData, CoreAudioNative.BufferListHeaderSize + b * CoreAudioNative.BufferStride);
                int byteSize = Marshal.ReadInt32(entry, 4);
                IntPtr dataPtr = Marshal.ReadIntPtr(entry, 8);
                if (byteSize <= 0 || dataPtr == IntPtr.Zero) continue;
                int floats = Math.Min(byteSize / 4, _zeroScratch.Length);
                if (floats > 0) Marshal.Copy(_zeroScratch, 0, dataPtr, floats);
            }
        }

        int OnPropertyChanged(uint objectId, uint numAddresses, IntPtr addresses, IntPtr clientData)
        {
            int addrStride = Marshal.SizeOf<AudioObjectPropertyAddress>();
            for (uint i = 0; i < numAddresses; i++)
            {
                var addr = Marshal.PtrToStructure<AudioObjectPropertyAddress>(IntPtr.Add(addresses, (int)(i * addrStride)));
                if (addr.Selector == CoreAudioNative.PropDeviceIsAlive)
                {
                    if (CoreAudioNative.TryGetUInt32(objectId, addr, out uint alive) && alive == 0)
                    {
                        Volatile.Write(ref _streaming, 0);
                        Volatile.Write(ref _resetRequested, 1);
                    }
                }
                else if (addr.Selector == CoreAudioNative.PropNominalSampleRate)
                {
                    if (CoreAudioNative.TryGetDouble(objectId, addr, out double sr) && sr > 0 && Math.Abs(sr - (objectId == _inDeviceId ? _inputRate : SampleRate)) > 1.0)
                    {
                        Volatile.Write(ref _resetRequested, 1);
                    }
                }
                else if (addr.Selector == CoreAudioNative.PropBufferFrameSize)
                {
                    if (CoreAudioNative.TryGetUInt32(objectId, addr, out uint bs) && bs > 0)
                    {
                        int previous = objectId == _inDeviceId ? _inputBlock : BufferSize;
                        if (bs != previous) Volatile.Write(ref _resetRequested, 1);
                        else Volatile.Write(ref _latenciesChanged, 1);
                    }
                }
            }
            return 0;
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

        public void RefreshLatenciesIfNeeded()
        {
            if (Interlocked.Exchange(ref _latenciesChanged, 0) == 0) return;
            QueryLatencies();
        }

        public void Stop()
        {
            Volatile.Write(ref _streaming, 0);

            if (_cbPropListener != null)
            {
                foreach (var (objId, addr) in _listeners)
                {
                    try { CoreAudioNative.RemovePropertyListener(objId, addr, _cbPropListener); } catch { }
                }
            }
            _listeners.Clear();

            if (_duplexIoProcId != IntPtr.Zero)
            {
                try { CoreAudioNative.DeviceStop(_inDeviceId, _duplexIoProcId); } catch { }
                try { CoreAudioNative.DestroyIOProcId(_inDeviceId, _duplexIoProcId); } catch { }
                _duplexIoProcId = IntPtr.Zero;
            }
            if (_inIoProcId != IntPtr.Zero)
            {
                try { CoreAudioNative.DeviceStop(_inDeviceId, _inIoProcId); } catch { }
                try { CoreAudioNative.DestroyIOProcId(_inDeviceId, _inIoProcId); } catch { }
                _inIoProcId = IntPtr.Zero;
            }
            if (_outIoProcId != IntPtr.Zero)
            {
                try { CoreAudioNative.DeviceStop(_outDeviceId, _outIoProcId); } catch { }
                try { CoreAudioNative.DestroyIOProcId(_outDeviceId, _outIoProcId); } catch { }
                _outIoProcId = IntPtr.Zero;
            }

            _cbDuplex = null;
            _cbInput = null;
            _cbOutput = null;
            _cbPropListener = null;
            _duplexProcess = null;
            _hasOutputBuffers = false;
            _inDeviceId = CoreAudioNative.UnknownObjectId;
            _outDeviceId = CoreAudioNative.UnknownObjectId;
            _sameDevice = false;
            _ring.Clear();
            _outRing.Clear();
            _bridge = null;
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
