using System;
using System.Runtime.InteropServices;

namespace TaskbarMeter
{
    /// <summary>
    /// NVIDIA 显卡功耗（NVML）。没有 NVIDIA 驱动时安静地返回 null。
    ///
    /// 为什么只有 NVIDIA：NVML 是唯一不需要管理员权限、不需要内核驱动、
    /// 随显卡驱动一起安装的通用功耗接口；AMD 没有对应的公开 DLL，
    /// Intel 核显的功耗已经包含在 CPU 封装（RAPL package）里，不能再加一遍。
    /// </summary>
    internal sealed class GpuPowerReader : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlInit();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlGetCount(out uint count);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlGetHandle(uint index, out IntPtr device);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlGetPowerUsage(IntPtr device, out uint powerMw);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlGetName(IntPtr device, IntPtr name, uint length);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlShutdown();

        private IntPtr _lib;
        private IntPtr[] _devices = new IntPtr[0];
        private NvmlGetPowerUsage _getPowerUsage;
        private NvmlGetName _getName;
        private NvmlShutdown _shutdown;
        private bool _ready;
        private bool _disposed;
        private DateTime _nextTry = DateTime.MinValue;
        private string _name;

        public double? PowerMw { get; private set; }
        public string Name { get { return _name; } }

        public void Poll()
        {
            if (_disposed) return;

            if (!_ready)
            {
                if (DateTime.UtcNow < _nextTry) return;
                _nextTry = DateTime.UtcNow.AddSeconds(60);
                if (!Initialize()) return;
            }

            try
            {
                double sum = 0;
                int n = 0;
                for (int i = 0; i < _devices.Length; i++)
                {
                    uint mw;
                    int st = _getPowerUsage(_devices[i], out mw);
                    if (st == 0 && mw <= 500000)
                    {
                        sum += mw;
                        n++;
                    }
                }
                PowerMw = n > 0 ? (double?)sum : null;
            }
            catch
            {
                PowerMw = null;
            }
        }

        private bool Initialize()
        {
            IntPtr lib = Native.LoadLibrary("nvml.dll");
            if (lib == IntPtr.Zero)
                lib = Native.LoadLibrary(@"C:\Program Files\NVIDIA Corporation\NVSMI\nvml.dll");
            if (lib == IntPtr.Zero) return false;

            try
            {
                NvmlInit init = Load<NvmlInit>(lib, "nvmlInit_v2");
                if (init == null) init = Load<NvmlInit>(lib, "nvmlInit");
                NvmlGetCount getCount = Load<NvmlGetCount>(lib, "nvmlDeviceGetCount_v2");
                if (getCount == null) getCount = Load<NvmlGetCount>(lib, "nvmlDeviceGetCount");
                NvmlGetHandle getHandle = Load<NvmlGetHandle>(lib, "nvmlDeviceGetHandleByIndex_v2");
                if (getHandle == null) getHandle = Load<NvmlGetHandle>(lib, "nvmlDeviceGetHandleByIndex");
                _getPowerUsage = Load<NvmlGetPowerUsage>(lib, "nvmlDeviceGetPowerUsage");
                _getName = Load<NvmlGetName>(lib, "nvmlDeviceGetName");
                _shutdown = Load<NvmlShutdown>(lib, "nvmlShutdown");

                if (init == null || getCount == null || getHandle == null || _getPowerUsage == null)
                {
                    Native.FreeLibrary(lib);
                    return false;
                }

                if (init() != 0)
                {
                    if (_shutdown != null) _shutdown();
                    Native.FreeLibrary(lib);
                    return false;
                }

                uint count;
                if (getCount(out count) != 0 || count == 0 || count > 16)
                {
                    if (_shutdown != null) _shutdown();
                    Native.FreeLibrary(lib);
                    return false;
                }

                IntPtr[] devices = new IntPtr[count];
                for (uint i = 0; i < count; i++)
                {
                    IntPtr dev;
                    if (getHandle(i, out dev) != 0 || dev == IntPtr.Zero)
                    {
                        if (_shutdown != null) _shutdown();
                        Native.FreeLibrary(lib);
                        return false;
                    }
                    devices[i] = dev;
                }

                _name = ReadName(devices[0], count);
                _devices = devices;
                _lib = lib;
                _ready = true;
                Log.Write("gpu power source: NVML, " + count + " device(s)");
                return true;
            }
            catch
            {
                try { Native.FreeLibrary(lib); } catch { }
                return false;
            }
        }

        private string ReadName(IntPtr device, uint count)
        {
            string name = null;
            if (_getName != null)
            {
                IntPtr buffer = Marshal.AllocHGlobal(128);
                try
                {
                    for (int i = 0; i < 128; i++) Marshal.WriteByte(buffer, i, 0);
                    if (_getName(device, buffer, 128) == 0)
                        name = Marshal.PtrToStringAnsi(buffer);
                }
                catch
                {
                    name = null;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            if (string.IsNullOrEmpty(name)) name = "NVIDIA GPU";
            return count > 1 ? name + " 等 " + count + " 块" : name;
        }

        private static T Load<T>(IntPtr lib, string name) where T : class
        {
            IntPtr p = Native.GetProcAddress(lib, name);
            if (p == IntPtr.Zero) return null;
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_lib != IntPtr.Zero)
                {
                    if (_shutdown != null) _shutdown();
                    Native.FreeLibrary(_lib);
                }
            }
            catch { }
            _lib = IntPtr.Zero;
            _devices = new IntPtr[0];
            _ready = false;
            PowerMw = null;
        }
    }
}
