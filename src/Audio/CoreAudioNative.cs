using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace GuitarProGamer
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct AudioObjectPropertyAddress
    {
        public uint Selector;
        public uint Scope;
        public uint Element;

        public AudioObjectPropertyAddress(uint selector, uint scope, uint element = 0)
        {
            Selector = selector;
            Scope = scope;
            Element = element;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AudioValueRange
    {
        public double Minimum;
        public double Maximum;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CoreAudioBuffer
    {
        public uint NumberChannels;
        public uint DataByteSize;
        public IntPtr Data;
    }

    /// <summary>Dynamic loader for macOS CoreAudio HAL and CoreFoundation (universal arm64 + x86_64, zero unsafe code).</summary>
    internal static class CoreAudioNative
    {
        public const uint SystemObjectId = 1;
        public const uint UnknownObjectId = 0;

        public const uint ScopeGlobal = 0x676C6F62; // 'glob'
        public const uint ScopeInput = 0x696E7074;  // 'inpt'
        public const uint ScopeOutput = 0x6F757470; // 'outp'
        public const uint ElementMain = 0;

        public const uint PropDevices = 0x64657623;               // 'dev#'
        public const uint PropDefaultInputDevice = 0x64496E20;    // 'dIn '
        public const uint PropDefaultOutputDevice = 0x644F7574;   // 'dOut'
        public const uint PropObjectName = 0x6C6E616D;            // 'lnam'
        public const uint PropElementName = 0x6C63686E;           // 'lchn'
        public const uint PropDeviceUid = 0x75696420;             // 'uid '
        public const uint PropDeviceIsAlive = 0x6C69766E;         // 'livn'
        public const uint PropStreamConfiguration = 0x736C6179;   // 'slay'
        public const uint PropNominalSampleRate = 0x6E737274;     // 'nsrt'
        public const uint PropAvailSampleRates = 0x6E737223;      // 'nsr#'
        public const uint PropBufferFrameSize = 0x6673697A;       // 'fsiz'
        public const uint PropBufferFrameSizeRange = 0x66737A23;  // 'fsz#'
        public const uint PropLatency = 0x6C746E63;               // 'ltnc'
        public const uint PropSafetyOffset = 0x73616674;          // 'saft'
        public const uint PropStreams = 0x73746D23;               // 'stm#'

        const uint CfStringEncodingUtf8 = 0x08000100;

        // On 64-bit macOS (both arm64 and x86_64), AudioBufferList has UInt32 mNumberBuffers + 4 bytes padding
        // before mBuffers[0] (whose alignment is 8 due to void* mData).
        public static readonly int BufferListHeaderSize = IntPtr.Size;
        public static readonly int BufferStride = Marshal.SizeOf<CoreAudioBuffer>();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int DeviceIOProc(
            uint inDevice,
            IntPtr inNow,
            IntPtr inInputData,
            IntPtr inInputTime,
            IntPtr outOutputData,
            IntPtr inOutputTime,
            IntPtr inClientData);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int PropertyListenerProc(
            uint inObjectId,
            uint inNumberAddresses,
            IntPtr inAddresses,
            IntPtr inClientData);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int GetPropertyDataSizeFn(uint objectId, ref AudioObjectPropertyAddress address, uint qualifierSize, IntPtr qualifierData, out uint outDataSize);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int GetPropertyDataFn(uint objectId, ref AudioObjectPropertyAddress address, uint qualifierSize, IntPtr qualifierData, ref uint ioDataSize, IntPtr outData);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int SetPropertyDataFn(uint objectId, ref AudioObjectPropertyAddress address, uint qualifierSize, IntPtr qualifierData, uint dataSize, IntPtr inData);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate byte HasPropertyFn(uint objectId, ref AudioObjectPropertyAddress address);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int AddPropertyListenerFn(uint objectId, ref AudioObjectPropertyAddress address, PropertyListenerProc listener, IntPtr clientData);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int RemovePropertyListenerFn(uint objectId, ref AudioObjectPropertyAddress address, PropertyListenerProc listener, IntPtr clientData);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int CreateIOProcIdFn(uint deviceId, DeviceIOProc proc, IntPtr clientData, out IntPtr outIoProcId);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int DestroyIOProcIdFn(uint deviceId, IntPtr ioProcId);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int DeviceStartFn(uint deviceId, IntPtr ioProcId);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int DeviceStopFn(uint deviceId, IntPtr ioProcId);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate nint CfStringGetLengthFn(IntPtr cfStr);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate nint CfStringGetMaxSizeFn(nint length, uint encoding);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate byte CfStringGetCStringFn(IntPtr cfStr, byte[] buffer, nint bufferSize, uint encoding);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void CfReleaseFn(IntPtr cf);

        static readonly object LoadGate = new();
        static bool _tried;
        static IntPtr _caLib;
        static IntPtr _cfLib;

        static GetPropertyDataSizeFn _getPropSize;
        static GetPropertyDataFn _getPropData;
        static SetPropertyDataFn _setPropData;
        static HasPropertyFn _hasProp;
        static AddPropertyListenerFn _addListener;
        static RemovePropertyListenerFn _removeListener;
        static CreateIOProcIdFn _createIOProc;
        static DestroyIOProcIdFn _destroyIOProc;
        static DeviceStartFn _deviceStart;
        static DeviceStopFn _deviceStop;

        static CfStringGetLengthFn _cfStrLen;
        static CfStringGetMaxSizeFn _cfStrMax;
        static CfStringGetCStringFn _cfStrCStr;
        static CfReleaseFn _cfRelease;

        public static bool IsSupported => OperatingSystem.IsMacOS() && EnsureLoaded();

        static T Bind<T>(IntPtr lib, string name) where T : Delegate
        {
            IntPtr sym = NativeLibrary.GetExport(lib, name);
            return Marshal.GetDelegateForFunctionPointer<T>(sym);
        }

        static bool EnsureLoaded()
        {
            lock (LoadGate)
            {
                if (_tried) return _caLib != IntPtr.Zero && _cfLib != IntPtr.Zero;
                _tried = true;
                if (!OperatingSystem.IsMacOS()) return false;
                IntPtr ca = IntPtr.Zero;
                IntPtr cf = IntPtr.Zero;
                try
                {
                    if (!NativeLibrary.TryLoad("/System/Library/Frameworks/CoreAudio.framework/CoreAudio", out ca))
                        return false;
                    if (!NativeLibrary.TryLoad("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", out cf))
                    {
                        NativeLibrary.Free(ca);
                        return false;
                    }

                    _getPropSize = Bind<GetPropertyDataSizeFn>(ca, "AudioObjectGetPropertyDataSize");
                    _getPropData = Bind<GetPropertyDataFn>(ca, "AudioObjectGetPropertyData");
                    _setPropData = Bind<SetPropertyDataFn>(ca, "AudioObjectSetPropertyData");
                    _hasProp = Bind<HasPropertyFn>(ca, "AudioObjectHasProperty");
                    _addListener = Bind<AddPropertyListenerFn>(ca, "AudioObjectAddPropertyListener");
                    _removeListener = Bind<RemovePropertyListenerFn>(ca, "AudioObjectRemovePropertyListener");
                    _createIOProc = Bind<CreateIOProcIdFn>(ca, "AudioDeviceCreateIOProcID");
                    _destroyIOProc = Bind<DestroyIOProcIdFn>(ca, "AudioDeviceDestroyIOProcID");
                    _deviceStart = Bind<DeviceStartFn>(ca, "AudioDeviceStart");
                    _deviceStop = Bind<DeviceStopFn>(ca, "AudioDeviceStop");

                    _cfStrLen = Bind<CfStringGetLengthFn>(cf, "CFStringGetLength");
                    _cfStrMax = Bind<CfStringGetMaxSizeFn>(cf, "CFStringGetMaximumSizeForEncoding");
                    _cfStrCStr = Bind<CfStringGetCStringFn>(cf, "CFStringGetCString");
                    _cfRelease = Bind<CfReleaseFn>(cf, "CFRelease");

                    _caLib = ca;
                    _cfLib = cf;
                    return true;
                }
                catch
                {
                    if (ca != IntPtr.Zero) NativeLibrary.Free(ca);
                    if (cf != IntPtr.Zero) NativeLibrary.Free(cf);
                    return false;
                }
            }
        }

        // ---------------------------------------------------------------- low-level wrappers

        public static bool HasProperty(uint objectId, AudioObjectPropertyAddress addr)
            => EnsureLoaded() && _hasProp(objectId, ref addr) != 0;

        public static int AddPropertyListener(uint objectId, AudioObjectPropertyAddress addr, PropertyListenerProc cb)
            => EnsureLoaded() ? _addListener(objectId, ref addr, cb, IntPtr.Zero) : -1;

        public static int RemovePropertyListener(uint objectId, AudioObjectPropertyAddress addr, PropertyListenerProc cb)
            => EnsureLoaded() ? _removeListener(objectId, ref addr, cb, IntPtr.Zero) : 0;

        public static int CreateIOProcId(uint deviceId, DeviceIOProc proc, out IntPtr ioProcId)
        {
            ioProcId = IntPtr.Zero;
            return EnsureLoaded() ? _createIOProc(deviceId, proc, IntPtr.Zero, out ioProcId) : -1;
        }

        public static int DestroyIOProcId(uint deviceId, IntPtr ioProcId)
            => EnsureLoaded() && ioProcId != IntPtr.Zero ? _destroyIOProc(deviceId, ioProcId) : 0;

        public static int DeviceStart(uint deviceId, IntPtr ioProcId)
            => EnsureLoaded() && ioProcId != IntPtr.Zero ? _deviceStart(deviceId, ioProcId) : -1;

        public static int DeviceStop(uint deviceId, IntPtr ioProcId)
            => EnsureLoaded() && ioProcId != IntPtr.Zero ? _deviceStop(deviceId, ioProcId) : 0;

        // ---------------------------------------------------------------- typed property helpers

        public static bool TryGetUInt32(uint objectId, AudioObjectPropertyAddress addr, out uint value)
        {
            value = 0;
            if (!EnsureLoaded()) return false;
            IntPtr mem = Marshal.AllocHGlobal(4);
            try
            {
                uint size = 4;
                if (_getPropData(objectId, ref addr, 0, IntPtr.Zero, ref size, mem) != 0) return false;
                value = unchecked((uint)Marshal.ReadInt32(mem));
                return true;
            }
            finally { Marshal.FreeHGlobal(mem); }
        }

        public static bool TrySetUInt32(uint objectId, AudioObjectPropertyAddress addr, uint value)
        {
            if (!EnsureLoaded()) return false;
            IntPtr mem = Marshal.AllocHGlobal(4);
            try
            {
                Marshal.WriteInt32(mem, unchecked((int)value));
                return _setPropData(objectId, ref addr, 0, IntPtr.Zero, 4, mem) == 0;
            }
            finally { Marshal.FreeHGlobal(mem); }
        }

        public static bool TryGetDouble(uint objectId, AudioObjectPropertyAddress addr, out double value)
        {
            value = 0.0;
            if (!EnsureLoaded()) return false;
            IntPtr mem = Marshal.AllocHGlobal(8);
            try
            {
                uint size = 8;
                if (_getPropData(objectId, ref addr, 0, IntPtr.Zero, ref size, mem) != 0) return false;
                value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(mem));
                return true;
            }
            finally { Marshal.FreeHGlobal(mem); }
        }

        public static bool TrySetDouble(uint objectId, AudioObjectPropertyAddress addr, double value)
        {
            if (!EnsureLoaded()) return false;
            IntPtr mem = Marshal.AllocHGlobal(8);
            try
            {
                Marshal.WriteInt64(mem, BitConverter.DoubleToInt64Bits(value));
                return _setPropData(objectId, ref addr, 0, IntPtr.Zero, 8, mem) == 0;
            }
            finally { Marshal.FreeHGlobal(mem); }
        }

        public static string GetCFString(uint objectId, AudioObjectPropertyAddress addr)
        {
            if (!EnsureLoaded()) return "";
            IntPtr mem = Marshal.AllocHGlobal(IntPtr.Size);
            try
            {
                Marshal.WriteIntPtr(mem, IntPtr.Zero);
                uint size = (uint)IntPtr.Size;
                if (_getPropData(objectId, ref addr, 0, IntPtr.Zero, ref size, mem) != 0) return "";
                IntPtr cfStr = Marshal.ReadIntPtr(mem);
                if (cfStr == IntPtr.Zero) return "";
                try
                {
                    nint len = _cfStrLen(cfStr);
                    if (len <= 0) return "";
                    nint maxBytes = _cfStrMax(len, CfStringEncodingUtf8) + 1;
                    if (maxBytes <= 1 || maxBytes > 65536) return "";
                    var buf = new byte[(int)maxBytes];
                    if (_cfStrCStr(cfStr, buf, maxBytes, CfStringEncodingUtf8) == 0) return "";
                    int nul = Array.IndexOf(buf, (byte)0);
                    return Encoding.UTF8.GetString(buf, 0, nul >= 0 ? nul : buf.Length);
                }
                finally { _cfRelease(cfStr); }
            }
            finally { Marshal.FreeHGlobal(mem); }
        }

        public static uint[] GetUInt32Array(uint objectId, AudioObjectPropertyAddress addr)
        {
            if (!EnsureLoaded()) return Array.Empty<uint>();
            if (_getPropSize(objectId, ref addr, 0, IntPtr.Zero, out uint size) != 0 || size < 4)
                return Array.Empty<uint>();
            IntPtr mem = Marshal.AllocHGlobal((int)size);
            try
            {
                if (_getPropData(objectId, ref addr, 0, IntPtr.Zero, ref size, mem) != 0)
                    return Array.Empty<uint>();
                int count = (int)(size / 4);
                var result = new uint[count];
                for (int i = 0; i < count; i++)
                    result[i] = unchecked((uint)Marshal.ReadInt32(mem, i * 4));
                return result;
            }
            finally { Marshal.FreeHGlobal(mem); }
        }

        public static AudioValueRange[] GetValueRanges(uint objectId, AudioObjectPropertyAddress addr)
        {
            if (!EnsureLoaded()) return Array.Empty<AudioValueRange>();
            int stride = Marshal.SizeOf<AudioValueRange>();
            if (_getPropSize(objectId, ref addr, 0, IntPtr.Zero, out uint size) != 0 || size < (uint)stride)
                return Array.Empty<AudioValueRange>();
            IntPtr mem = Marshal.AllocHGlobal((int)size);
            try
            {
                if (_getPropData(objectId, ref addr, 0, IntPtr.Zero, ref size, mem) != 0)
                    return Array.Empty<AudioValueRange>();
                int count = (int)(size / (uint)stride);
                var result = new AudioValueRange[count];
                for (int i = 0; i < count; i++)
                    result[i] = Marshal.PtrToStructure<AudioValueRange>(IntPtr.Add(mem, i * stride));
                return result;
            }
            finally { Marshal.FreeHGlobal(mem); }
        }

        /// <summary>Returns the channel count of each AudioBuffer in the device's stream configuration for the given scope.</summary>
        public static int[] GetStreamBufferChannels(uint deviceId, uint scope)
        {
            if (!EnsureLoaded()) return Array.Empty<int>();
            var addr = new AudioObjectPropertyAddress(PropStreamConfiguration, scope, ElementMain);
            if (_getPropSize(deviceId, ref addr, 0, IntPtr.Zero, out uint size) != 0 || size < (uint)BufferListHeaderSize)
                return Array.Empty<int>();
            IntPtr mem = Marshal.AllocHGlobal((int)size);
            try
            {
                if (_getPropData(deviceId, ref addr, 0, IntPtr.Zero, ref size, mem) != 0)
                    return Array.Empty<int>();
                int numBufs = Marshal.ReadInt32(mem, 0);
                if (numBufs <= 0) return Array.Empty<int>();
                int maxFit = (int)((size - (uint)BufferListHeaderSize) / (uint)BufferStride);
                if (numBufs > maxFit) numBufs = maxFit;
                var counts = new int[numBufs];
                for (int i = 0; i < numBufs; i++)
                {
                    IntPtr entry = IntPtr.Add(mem, BufferListHeaderSize + i * BufferStride);
                    counts[i] = Marshal.ReadInt32(entry, 0);
                }
                return counts;
            }
            finally { Marshal.FreeHGlobal(mem); }
        }

        public static int GetHardwareLatencyFrames(uint deviceId, uint scope)
        {
            if (!EnsureLoaded() || deviceId == UnknownObjectId) return 0;
            uint total = 0;
            if (TryGetUInt32(deviceId, new AudioObjectPropertyAddress(PropLatency, scope, ElementMain), out uint devLat))
                total += devLat;
            if (TryGetUInt32(deviceId, new AudioObjectPropertyAddress(PropSafetyOffset, scope, ElementMain), out uint safety))
                total += safety;
            var streams = GetUInt32Array(deviceId, new AudioObjectPropertyAddress(PropStreams, scope, ElementMain));
            if (streams.Length > 0 && TryGetUInt32(streams[0], new AudioObjectPropertyAddress(PropLatency, ScopeGlobal, ElementMain), out uint streamLat))
                total += streamLat;
            return (int)total;
        }
    }
}
