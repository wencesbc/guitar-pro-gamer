using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using Godot;

namespace GuitarProGamer
{
    public sealed class AsioConfig
    {
        public string DriverName = "";
        public string InputChannelSpec = "0";
        public string OutputChannelSpec = "0+1";
        public bool EnableOutput = true;
        public double PreferredSampleRate = 48000.0;
        public int OutputChannelCount;
    }

    /// <summary>Godot's backing and clicks wait here. Direct guitar monitoring bypasses this queue.</summary>
    internal sealed class AsioGameQueue
    {
        readonly AsioRingBuffer _frames;
        readonly double _rate;
        readonly int _blockSize;
        int _remaining;
        double _delayFrames = -1;
        long _underruns;

        public int TargetFill { get; }
        public int MaxFill { get; }
        public int Available => _frames.Available;
        public bool Primed => Volatile.Read(ref _delayFrames) >= 0;
        public long Underruns => Interlocked.Read(ref _underruns);

        public AsioGameQueue(double rate, int blockSize)
        {
            _rate = rate;
            _blockSize = blockSize;
            TargetFill = Math.Max(blockSize * 4, (int)Math.Round(rate * 0.025));
            MaxFill = Math.Max(TargetFill * 3, (int)Math.Round(rate * 0.095));
            _frames = new AsioRingBuffer(Math.Max(32768, MaxFill));
        }

        public double LatencySeconds
        {
            get
            {
                double delay = Volatile.Read(ref _delayFrames);
                // While priming, predict whole callbacks skipped before the first block plays.
                if (delay < 0) delay = (TargetFill - 1) / _blockSize * _blockSize;
                return delay / _rate;
            }
        }

        public void WriteStereo(Vector2[] frames, int count) => _frames.WriteStereo(frames, count);

        public int Read(Vector2[] block, int count = 0)
        {
            int want = count > 0 ? count : _blockSize;
            int available = _frames.Available;
            double delay = Volatile.Read(ref _delayFrames);
            if (delay < 0 && available < TargetFill) return 0;

            int n = _frames.Read(block, Math.Min(available, want));
            if (n < want)
            {
                Volatile.Write(ref _delayFrames, -1);
                Interlocked.Increment(ref _underruns);
            }
            else if (available > _remaining)
            {
                // Sample only on fresh batches. Between Godot frames the queue drains in
                // steps, but the sound does not speed up. This block is already in ASIO.
                int queued = available - n;
                int fresh = available - _remaining;
                double weight = fresh / (0.2 * _rate + fresh);
                Volatile.Write(ref _delayFrames, delay < 0 ? queued : delay + weight * (queued - delay));
            }
            _remaining = available - n;
            return n;
        }
    }

    /// <summary>Manages an ASIO driver on a dedicated STA thread with a Win32 message pump.</summary>
    public sealed class AsioSession : IDisposable, IDuplexSession
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void BufferSwitchDelegate(int doubleBufferIndex, int directProcess);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void SampleRateDidChangeDelegate(double sampleRate);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int AsioMessageDelegate(int selector, int value, IntPtr message, IntPtr opt);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr BufferSwitchTimeInfoDelegate(IntPtr timeInfo, int doubleBufferIndex, int directProcess);

        public static bool IsSupported => AsioNative.IsSupported;
        public static AsioDriverInfo[] ListDrivers() => AsioNative.ListDrivers();

        readonly AsioRingBuffer _ring = new(32768);
        readonly AsioRingBuffer _outRing = new(32768);
        volatile AsioGameQueue _gameOutRing;
        readonly Vector2[] _resampleScratch = new Vector2[8192];
        readonly ConcurrentQueue<Action> _commands = new();
        double _resamplePos;
        Vector2 _lastGameFrame;
        GCLatencyMode _prevGcMode;
        bool _gcModeChanged;

        Thread _staThread;
        IntPtr _wakeEvent;
        volatile bool _stopThread;

        AsioNativeDriver _driver;
        IntPtr _bufferInfosPtr;
        IntPtr _callbacksPtr;

        // Keep strong references to callback delegates until after DisposeBuffers().
        BufferSwitchDelegate _cbBufferSwitch;
        SampleRateDidChangeDelegate _cbSampleRateChanged;
        AsioMessageDelegate _cbAsioMessage;
        BufferSwitchTimeInfoDelegate _cbBufferSwitchTimeInfo;

        AsioBufferInfo[] _inBufInfos = Array.Empty<AsioBufferInfo>();
        AsioBufferInfo[] _outBufInfos = Array.Empty<AsioBufferInfo>();
        AsioSampleType[] _inTypes = Array.Empty<AsioSampleType>();
        AsioSampleType[] _outTypes = Array.Empty<AsioSampleType>();
        byte[][] _inRaw = Array.Empty<byte[]>();
        float[][] _inFloat = Array.Empty<float[]>();
        byte[][] _outRaw = Array.Empty<byte[]>();
        float[][] _outFloat = Array.Empty<float[]>();
        byte[][] _outZero = Array.Empty<byte[]>();
        Vector2[] _gameMixBuf = Array.Empty<Vector2>();

        Action<float[][], int, float[][], int, int> _duplexProcess;
        bool _hasOutputBuffers;
        bool _supportsOutputReady = true;
        bool _buffersCreated;
        bool _driverStarted;

        int _streaming;
        int _resetRequested;
        int _latenciesChanged;
        int _bufferSize;
        int _inputLatency;
        int _outputLatency;
        double _sampleRate = 48000.0;

        public bool Running => Volatile.Read(ref _streaming) != 0;
        public string DriverName { get; private set; } = "";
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

        public string Start(
            AsioConfig config,
            IntPtr hwnd,
            Action<double> onPrepare = null,
            Action<float[][], int, float[][], int, int> duplexProcess = null)
        {
            Stop();
            if (!IsSupported) return "ASIO is only supported on 64-bit Windows.";
            if (config == null) return "Missing ASIO configuration.";

            var drivers = ListDrivers();
            if (drivers.Length == 0) return "No ASIO drivers found.";
            var info = string.IsNullOrWhiteSpace(config.DriverName)
                ? drivers[0]
                : drivers.FirstOrDefault(d => string.Equals(d.Name, config.DriverName, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(info.Clsid))
                return $"ASIO driver '{config.DriverName}' was not found.";

            _ring.Clear();
            _outRing.Clear();
            _resamplePos = 0.0;
            _lastGameFrame = Vector2.Zero;
            _duplexProcess = duplexProcess;
            _resetRequested = 0;
            _latenciesChanged = 0;
            _supportsOutputReady = true;
            _stopThread = false;
            _wakeEvent = AsioNative.CreateEventW(IntPtr.Zero, false, false, null);
            if (_wakeEvent == IntPtr.Zero) return "Could not create ASIO worker event.";

            using var ready = new ManualResetEventSlim(false);
            string initError = "";

            _staThread = new Thread(() => StaLoop(info, config, hwnd, onPrepare, ready, out initError))
            {
                IsBackground = true,
                Name = "AsioSTA",
            };
            if (OperatingSystem.IsWindows()) _staThread.SetApartmentState(ApartmentState.STA);
            _staThread.Start();

            ready.Wait();
            if (!string.IsNullOrEmpty(initError))
            {
                Stop();
                return initError;
            }
            if (!_gcModeChanged)
            {
                _prevGcMode = GCSettings.LatencyMode;
                GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
                _gcModeChanged = true;
            }
            return "";
        }

        void StaLoop(AsioDriverInfo info, AsioConfig config, IntPtr hwnd, Action<double> onPrepare, ManualResetEventSlim ready, out string initError)
        {
            initError = "";
            int coHr = AsioNative.CoInitializeEx(IntPtr.Zero, AsioNative.COINIT_APARTMENTTHREADED);
            bool comInitialized = coHr >= 0;
            try
            {
                initError = StartOnSta(info, config, hwnd, onPrepare);
                ready.Set();
                if (!string.IsNullOrEmpty(initError)) return;

                var handles = new[] { _wakeEvent };
                while (!_stopThread)
                {
                    DrainCommands();
                    if (_stopThread) break;
                    PumpMessages();
                    AsioNative.MsgWaitForMultipleObjects(1, handles, false, 50, AsioNative.QS_ALLINPUT);
                }
            }
            catch (Exception ex)
            {
                if (!ready.IsSet)
                {
                    initError = ex.Message;
                    ready.Set();
                }
                else
                {
                    GD.PushWarning($"[asio] STA loop error: {ex.Message}");
                }
            }
            finally
            {
                CleanupOnSta();
                if (comInitialized) AsioNative.CoUninitialize();
            }
        }

        void DrainCommands()
        {
            while (_commands.TryDequeue(out var cmd))
            {
                try { cmd(); }
                catch (Exception ex) { GD.PushWarning($"[asio] command error: {ex.Message}"); }
            }
        }

        static void PumpMessages()
        {
            while (AsioNative.PeekMessageW(out var msg, IntPtr.Zero, 0, 0, AsioNative.PM_REMOVE))
            {
                AsioNative.TranslateMessage(ref msg);
                AsioNative.DispatchMessageW(ref msg);
            }
        }

        string StartOnSta(AsioDriverInfo info, AsioConfig config, IntPtr hwnd, Action<double> onPrepare)
        {
            _driver = AsioNativeDriver.Create(info.Clsid, out string createErr);
            if (_driver == null) return createErr;

            IntPtr sysHandle = hwnd != IntPtr.Zero ? hwnd : AsioNative.GetDesktopWindow();
            if (!_driver.Init(sysHandle))
            {
                string drvErr = _driver.GetErrorMessage();
                return string.IsNullOrEmpty(drvErr) ? $"ASIO init failed for '{info.Name}'." : drvErr;
            }

            DriverName = info.Name;
            int err = _driver.GetChannels(out int numIn, out int numOut);
            if (err != (int)AsioError.OK || numIn <= 0)
                return $"ASIO driver '{info.Name}' reported no input channels (err={err}).";

            var inDescs = new AsioChannelDesc[numIn];
            for (int i = 0; i < numIn; i++)
            {
                if (_driver.GetChannelInfo(i, true, out var desc) != (int)AsioError.OK)
                    return $"Could not read ASIO input channel {i} info.";
                inDescs[i] = desc;
            }
            var outDescs = new AsioChannelDesc[Math.Max(numOut, 0)];
            for (int i = 0; i < numOut; i++)
            {
                if (_driver.GetChannelInfo(i, false, out var desc) != (int)AsioError.OK)
                    outDescs[i] = new AsioChannelDesc(i, false, $"Output {i + 1}", AsioSampleType.Int32LSB, 0);
                else
                    outDescs[i] = desc;
            }
            InputChannels = inDescs;
            OutputChannels = outDescs;

            // Respect the hardware's current sample rate first so changes in the driver panel stick.
            double rate = 0;
            if (_driver.GetSampleRate(out rate) != (int)AsioError.OK || rate <= 0)
            {
                rate = config.PreferredSampleRate > 0 ? config.PreferredSampleRate : 48000.0;
                if (_driver.CanSampleRate(rate) == (int)AsioError.OK)
                {
                    if (_driver.SetSampleRate(rate) != (int)AsioError.OK)
                        _driver.GetSampleRate(out rate);
                }
                else if (_driver.GetSampleRate(out rate) != (int)AsioError.OK || rate <= 0)
                {
                    return $"Could not determine ASIO sample rate for '{info.Name}'.";
                }
            }
            if (rate <= 0) rate = 48000.0;
            Volatile.Write(ref _sampleRate, rate);

            err = _driver.GetBufferSize(out int minSize, out int maxSize, out int prefSize, out _);
            int bufSize = 256;
            if (err == (int)AsioError.OK && prefSize > 0)
                bufSize = Math.Clamp(prefSize, Math.Max(minSize, 16), Math.Max(maxSize, prefSize));
            else if (err == (int)AsioError.OK && maxSize > 0)
                bufSize = Math.Clamp(256, Math.Max(minSize, 16), maxSize);
            Volatile.Write(ref _bufferSize, bufSize);

            var choice = AsioChannelChoice.Resolve(inDescs, config.InputChannelSpec);
            ActiveChannelId = choice.Id;
            int[] activeInputs = choice.IsStereo ? new[] { choice.Left, choice.Right } : new[] { choice.Left };
            foreach (int ch in activeInputs)
            {
                if (!AsioSampleConvert.IsSupported(inDescs[ch].SampleType))
                    return $"Unsupported ASIO input sample format: {inDescs[ch].SampleType}.";
            }

            int[] activeOutputs = Array.Empty<int>();
            bool wantOut = config.EnableOutput || config.OutputChannelCount > 0 || _duplexProcess != null;
            if (wantOut && numOut > 0)
            {
                var outChoice = AsioChannelChoice.ResolveOutput(outDescs, config.OutputChannelSpec);
                ActiveOutputChannelId = outChoice.Id;
                activeOutputs = outChoice.IsStereo ? new[] { outChoice.Left, outChoice.Right } : new[] { outChoice.Left };
                foreach (int ch in activeOutputs)
                {
                    if (!AsioSampleConvert.IsSupported(outDescs[ch].SampleType))
                        return $"Unsupported ASIO output sample format: {outDescs[ch].SampleType}.";
                }
            }
            else
            {
                ActiveOutputChannelId = "";
            }

            _cbBufferSwitch = OnBufferSwitch;
            _cbSampleRateChanged = OnSampleRateDidChange;
            _cbAsioMessage = OnAsioMessage;
            _cbBufferSwitchTimeInfo = OnBufferSwitchTimeInfo;

            var callbacks = new AsioCallbacks
            {
                BufferSwitch = Marshal.GetFunctionPointerForDelegate(_cbBufferSwitch),
                SampleRateDidChange = Marshal.GetFunctionPointerForDelegate(_cbSampleRateChanged),
                AsioMessage = Marshal.GetFunctionPointerForDelegate(_cbAsioMessage),
                BufferSwitchTimeInfo = Marshal.GetFunctionPointerForDelegate(_cbBufferSwitchTimeInfo),
            };
            _callbacksPtr = Marshal.AllocHGlobal(Marshal.SizeOf<AsioCallbacks>());
            Marshal.StructureToPtr(callbacks, _callbacksPtr, false);

            if (!TryCreateBuffers(activeInputs, inDescs, activeOutputs, outDescs, bufSize, out err))
            {
                if (activeOutputs.Length == 0 && numOut > 0)
                {
                    var fallbackChoice = AsioChannelChoice.ResolveOutput(outDescs, config.OutputChannelSpec);
                    int[] fallbackOut = fallbackChoice.IsStereo ? new[] { fallbackChoice.Left, fallbackChoice.Right } : new[] { fallbackChoice.Left };
                    ActiveOutputChannelId = fallbackChoice.Id;
                    if (!TryCreateBuffers(activeInputs, inDescs, fallbackOut, outDescs, bufSize, out err))
                        return $"ASIO createBuffers failed (err={err}): {_driver.GetErrorMessage()}";
                }
                else
                {
                    return $"ASIO createBuffers failed (err={err}): {_driver.GetErrorMessage()}";
                }
            }

            QueryLatencies();
            onPrepare?.Invoke(rate);

            err = _driver.Start();
            if (err != (int)AsioError.OK)
                return $"ASIO start failed (err={err}): {_driver.GetErrorMessage()}";

            _driverStarted = true;
            Volatile.Write(ref _streaming, 1);
            return "";
        }

        bool TryCreateBuffers(int[] activeInputs, AsioChannelDesc[] inDescs, int[] activeOutputs, AsioChannelDesc[] outDescs, int bufSize, out int err)
        {
            if (_bufferInfosPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_bufferInfosPtr);
                _bufferInfosPtr = IntPtr.Zero;
            }

            int inCount = activeInputs.Length;
            int outCount = activeOutputs.Length;
            int total = inCount + outCount;
            int infoSize = Marshal.SizeOf<AsioBufferInfo>();
            _bufferInfosPtr = Marshal.AllocHGlobal(infoSize * total);

            for (int i = 0; i < inCount; i++)
            {
                var bi = new AsioBufferInfo { IsInput = 1, ChannelNum = activeInputs[i] };
                Marshal.StructureToPtr(bi, IntPtr.Add(_bufferInfosPtr, i * infoSize), false);
            }
            for (int j = 0; j < outCount; j++)
            {
                var bi = new AsioBufferInfo { IsInput = 0, ChannelNum = activeOutputs[j] };
                Marshal.StructureToPtr(bi, IntPtr.Add(_bufferInfosPtr, (inCount + j) * infoSize), false);
            }

            err = _driver.CreateBuffers(_bufferInfosPtr, total, bufSize, _callbacksPtr);
            if (err != (int)AsioError.OK)
            {
                Marshal.FreeHGlobal(_bufferInfosPtr);
                _bufferInfosPtr = IntPtr.Zero;
                return false;
            }
            _buffersCreated = true;

            _inBufInfos = new AsioBufferInfo[inCount];
            _inTypes = new AsioSampleType[inCount];
            _inRaw = new byte[inCount][];
            _inFloat = new float[inCount][];
            for (int i = 0; i < inCount; i++)
            {
                var bi = Marshal.PtrToStructure<AsioBufferInfo>(IntPtr.Add(_bufferInfosPtr, i * infoSize));
                if (bi.Buffer0 == IntPtr.Zero || bi.Buffer1 == IntPtr.Zero)
                {
                    _driver.DisposeBuffers();
                    _buffersCreated = false;
                    Marshal.FreeHGlobal(_bufferInfosPtr);
                    _bufferInfosPtr = IntPtr.Zero;
                    err = (int)AsioError.NoMemory;
                    return false;
                }
                _inBufInfos[i] = bi;
                _inTypes[i] = inDescs[activeInputs[i]].SampleType;
                int bytes = bufSize * AsioSampleConvert.BytesPerSample(_inTypes[i]);
                _inRaw[i] = new byte[bytes];
                _inFloat[i] = new float[bufSize];
            }

            _hasOutputBuffers = outCount > 0;
            _outBufInfos = new AsioBufferInfo[outCount];
            _outTypes = new AsioSampleType[outCount];
            _outRaw = new byte[outCount][];
            _outFloat = new float[outCount][];
            _outZero = new byte[outCount][];
            _gameMixBuf = outCount > 0 ? new Vector2[bufSize] : Array.Empty<Vector2>();
            _gameOutRing = outCount > 0 ? new AsioGameQueue(SampleRate, bufSize) : null;
            for (int j = 0; j < outCount; j++)
            {
                var bi = Marshal.PtrToStructure<AsioBufferInfo>(IntPtr.Add(_bufferInfosPtr, (inCount + j) * infoSize));
                _outBufInfos[j] = bi;
                _outTypes[j] = outDescs[activeOutputs[j]].SampleType;
                int bps = AsioSampleConvert.BytesPerSample(_outTypes[j]);
                int bytes = bps > 0 ? bufSize * bps : 0;
                _outRaw[j] = new byte[bytes];
                _outFloat[j] = new float[bufSize];
                _outZero[j] = new byte[bytes];
                if (bytes > 0)
                {
                    if (bi.Buffer0 != IntPtr.Zero) Marshal.Copy(_outZero[j], 0, bi.Buffer0, bytes);
                    if (bi.Buffer1 != IntPtr.Zero) Marshal.Copy(_outZero[j], 0, bi.Buffer1, bytes);
                }
            }
            return true;
        }

        void QueryLatencies()
        {
            if (_driver == null) return;
            if (_driver.GetLatencies(out int inLat, out int outLat) == (int)AsioError.OK)
            {
                Volatile.Write(ref _inputLatency, Math.Max(inLat, 0));
                Volatile.Write(ref _outputLatency, Math.Max(outLat, 0));
            }
        }

        void CleanupOnSta()
        {
            Volatile.Write(ref _streaming, 0);
            if (_driver != null)
            {
                if (_driverStarted)
                {
                    try { _driver.Stop(); } catch { }
                    _driverStarted = false;
                }
                if (_buffersCreated)
                {
                    try { _driver.DisposeBuffers(); } catch { }
                    _buffersCreated = false;
                }
                _driver.Dispose();
                _driver = null;
            }
            if (_bufferInfosPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_bufferInfosPtr); _bufferInfosPtr = IntPtr.Zero; }
            if (_callbacksPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_callbacksPtr); _callbacksPtr = IntPtr.Zero; }
            _cbBufferSwitch = null;
            _cbSampleRateChanged = null;
            _cbAsioMessage = null;
            _cbBufferSwitchTimeInfo = null;
            _inBufInfos = Array.Empty<AsioBufferInfo>();
            _outBufInfos = Array.Empty<AsioBufferInfo>();
            _hasOutputBuffers = false;
            _gameOutRing = null;
        }

        void OnBufferSwitch(int doubleBufferIndex, int directProcess)
        {
            if (Volatile.Read(ref _streaming) == 0 || (doubleBufferIndex != 0 && doubleBufferIndex != 1)) return;
            int bufSize = _bufferSize;
            int inCount = _inBufInfos.Length;
            for (int i = 0; i < inCount; i++)
            {
                IntPtr ptr = doubleBufferIndex == 0 ? _inBufInfos[i].Buffer0 : _inBufInfos[i].Buffer1;
                if (ptr != IntPtr.Zero)
                {
                    Marshal.Copy(ptr, _inRaw[i], 0, _inRaw[i].Length);
                    AsioSampleConvert.ReadToFloat(_inTypes[i], _inRaw[i], _inFloat[i], bufSize);
                }
                else
                {
                    Array.Clear(_inFloat[i], 0, bufSize);
                }
            }

            if (inCount == 1) _ring.WriteMono(_inFloat[0], bufSize);
            else if (inCount >= 2) _ring.WriteStereo(_inFloat[0], _inFloat[1], bufSize);

            if (_hasOutputBuffers)
            {
                int outCount = _outBufInfos.Length;
                var duplex = _duplexProcess;
                if (duplex != null)
                {
                    duplex(_inFloat, inCount, _outFloat, outCount, bufSize);
                    if (outCount >= 2) _outRing.WriteStereo(_outFloat[0], _outFloat[1], bufSize);
                    else if (outCount == 1) _outRing.WriteMono(_outFloat[0], bufSize);
                }
                else
                {
                    for (int j = 0; j < outCount; j++)
                        Array.Clear(_outFloat[j], 0, bufSize);
                }

                int gm = _gameOutRing.Read(_gameMixBuf);
                if (gm > 0 && gm < bufSize)
                {
                    int fade = Math.Min(gm, 32);
                    for (int i = 0; i < fade; i++)
                    {
                        float g = (fade - 1 - i) / (float)Math.Max(fade, 1);
                        int idx = gm - fade + i;
                        _gameMixBuf[idx] = new Vector2(_gameMixBuf[idx].X * g, _gameMixBuf[idx].Y * g);
                    }
                }
                if (gm > 0)
                {
                    for (int i = 0; i < gm; i++)
                    {
                        float gl = _gameMixBuf[i].X;
                        float gr = _gameMixBuf[i].Y;
                        if (outCount >= 2)
                        {
                            _outFloat[0][i] = Math.Clamp(_outFloat[0][i] + gl, -0.98f, 0.98f);
                            _outFloat[1][i] = Math.Clamp(_outFloat[1][i] + gr, -0.98f, 0.98f);
                        }
                        else if (outCount == 1)
                        {
                            _outFloat[0][i] = Math.Clamp(_outFloat[0][i] + (gl + gr) * 0.5f, -0.98f, 0.98f);
                        }
                    }
                }

                if (duplex != null || gm > 0)
                {
                    for (int j = 0; j < outCount; j++)
                    {
                        if (_outRaw[j].Length == 0) continue;
                        AsioSampleConvert.WriteFromFloat(_outTypes[j], _outFloat[j], _outRaw[j], bufSize);
                        IntPtr ptr = doubleBufferIndex == 0 ? _outBufInfos[j].Buffer0 : _outBufInfos[j].Buffer1;
                        if (ptr != IntPtr.Zero) Marshal.Copy(_outRaw[j], 0, ptr, _outRaw[j].Length);
                    }
                }
                else
                {
                    for (int j = 0; j < outCount; j++)
                    {
                        if (_outZero[j].Length == 0) continue;
                        IntPtr ptr = doubleBufferIndex == 0 ? _outBufInfos[j].Buffer0 : _outBufInfos[j].Buffer1;
                        if (ptr != IntPtr.Zero) Marshal.Copy(_outZero[j], 0, ptr, _outZero[j].Length);
                    }
                }
                if (_supportsOutputReady && _driver != null)
                {
                    if (_driver.OutputReady() != (int)AsioError.OK) _supportsOutputReady = false;
                }
            }
        }

        IntPtr OnBufferSwitchTimeInfo(IntPtr timeInfo, int doubleBufferIndex, int directProcess)
        {
            OnBufferSwitch(doubleBufferIndex, directProcess);
            return timeInfo;
        }

        void OnSampleRateDidChange(double sampleRate)
        {
            Volatile.Write(ref _resetRequested, 1);
        }

        int OnAsioMessage(int selector, int value, IntPtr message, IntPtr opt)
        {
            switch (selector)
            {
                case AsioMessageSelector.SelectorSupported:
                    return value switch
                    {
                        AsioMessageSelector.SelectorSupported or
                        AsioMessageSelector.EngineVersion or
                        AsioMessageSelector.ResetRequest or
                        AsioMessageSelector.BufferSizeChange or
                        AsioMessageSelector.ResyncRequest or
                        AsioMessageSelector.LatenciesChanged or
                        AsioMessageSelector.SupportsTimeInfo or
                        AsioMessageSelector.Overload => 1,
                        _ => 0,
                    };
                case AsioMessageSelector.EngineVersion:
                    return 2;
                case AsioMessageSelector.ResetRequest:
                case AsioMessageSelector.BufferSizeChange:
                case AsioMessageSelector.ResyncRequest:
                    Volatile.Write(ref _resetRequested, 1);
                    return 1;
                case AsioMessageSelector.LatenciesChanged:
                    Volatile.Write(ref _latenciesChanged, 1);
                    return 1;
                case AsioMessageSelector.SupportsTimeInfo:
                case AsioMessageSelector.Overload:
                    return 1;
                default:
                    return 0;
            }
        }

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
            if (_staThread == null || _wakeEvent == IntPtr.Zero) return;
            _commands.Enqueue(QueryLatencies);
            AsioNative.SetEvent(_wakeEvent);
        }

        public void OpenControlPanel()
        {
            if (_staThread == null || _wakeEvent == IntPtr.Zero) return;
            _commands.Enqueue(() => _driver?.ControlPanel());
            AsioNative.SetEvent(_wakeEvent);
        }

        public void Stop()
        {
            Volatile.Write(ref _streaming, 0);
            _stopThread = true;
            if (_wakeEvent != IntPtr.Zero) AsioNative.SetEvent(_wakeEvent);
            if (_staThread != null)
            {
                if (Thread.CurrentThread != _staThread) _staThread.Join(2000);
                _staThread = null;
            }
            if (_wakeEvent != IntPtr.Zero)
            {
                AsioNative.CloseHandle(_wakeEvent);
                _wakeEvent = IntPtr.Zero;
            }
            while (_commands.TryDequeue(out _)) { }
            _duplexProcess = null;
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
