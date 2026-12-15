using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TaskbarMeter
{
    /// <summary>
    /// 功耗数据源。三层，按可信度从高到低：
    ///   1. 电池放电功率  —— 系统直流侧真实功耗（笔记本不插电时）
    ///   2. Power Meter  —— 部分平台把整机/适配器功率暴露成性能计数器
    ///   3. Energy Meter (RAPL) —— Intel CPU 封装功耗，普通权限即可读，用于估算
    /// 全部读不到时返回 null，UI 显示 "--"，绝不编数字。
    /// </summary>
    internal sealed class PowerMonitor : IDisposable
    {
        private PerformanceCounter _cpu;
        private PerformanceCounter _platform;
        private PerformanceCounter _dram;
        private int _platformZeroStreak;
        private readonly GpuPowerReader _gpu = new GpuPowerReader();

        public double? CpuMw { get; private set; }
        public double? PlatformMw { get; private set; }
        public double? BatteryMw { get; private set; }
        public double? DramMw { get; private set; }
        public double? GpuMw { get { return _gpu.PowerMw; } }
        public string GpuName { get { return _gpu.Name; } }

        public bool AcOnline { get; private set; }
        public bool Charging { get; private set; }
        public bool Discharging { get; private set; }
        public int BatteryPercent { get; private set; }
        public bool BatteryPresent { get; private set; }

        public string CpuSourceName { get; private set; }
        public string PlatformSourceName { get; private set; }

        public void Initialize()
        {
            EnsureCounters();
        }

        private DateTime _nextRetry = DateTime.MinValue;

        public void Poll()
        {
            // 计数器有可能在开机早期或设备睡眠后创建失败；失败了不能就此永久失去 CPU 功耗，
            // 每分钟重试一次（代价可忽略）。注意只补缺失的那个，不能把已经可用的计数器重建一遍。
            if ((_cpu == null || _platform == null || _dram == null) && DateTime.UtcNow >= _nextRetry)
            {
                _nextRetry = DateTime.UtcNow.AddSeconds(60);
                bool beforeCpu = _cpu != null, beforePlatform = _platform != null, beforeDram = _dram != null;
                EnsureCounters();
                if ((_cpu != null) != beforeCpu || (_platform != null) != beforePlatform || (_dram != null) != beforeDram)
                    Log.Write("power counters retry ok: cpu=" + (_cpu != null) + " platform=" + (_platform != null) +
                              " dram=" + (_dram != null));
            }

            ReadBattery();
            ReadCpu();
            ReadPlatform();
            ReadDram();
            _gpu.Poll();
        }

        private void EnsureCounters()
        {
            if (_cpu == null)
            {
                _cpu = CreateCounter("Energy Meter", "Power",
                    new string[] { "rapl_package0_pkg", "package0_pkg", "pkg" },
                    new string[] { "dram", "pp0", "pp1", "_total", "core" }, true);
                CpuSourceName = _cpu == null ? null : "Energy Meter / " + _cpu.InstanceName;
            }

            if (_platform == null)
            {
                _platform = CreateCounter("Power Meter", "Power",
                    new string[] { "power meter", "system" }, new string[] { "_total" }, true);
                PlatformSourceName = _platform == null ? null : "Power Meter / " + _platform.InstanceName;
            }

            if (_dram == null)
            {
                // DRAM 不是每个平台都有；必须精确匹配 dram 实例，不能拿别的实例凑数
                _dram = CreateCounter("Energy Meter", "Power",
                    new string[] { "dram" }, new string[] { "pkg", "pp0", "pp1", "core", "_total" }, false);
            }
        }

        private void ReadCpu()
        {
            if (_cpu == null) return;
            try
            {
                float v = _cpu.NextValue();
                if (v > 0 && v <= 300000) CpuMw = v;   // 300 W 上限：超出即脏值
            }
            catch
            {
                _cpu.Dispose();
                _cpu = null;
                CpuMw = null;
            }
        }

        private void ReadPlatform()
        {
            if (_platform == null) return;
            try
            {
                float v = _platform.NextValue();
                if (v > 500 && v <= 300000)
                {
                    PlatformMw = v;
                    _platformZeroStreak = 0;
                }
                else if (++_platformZeroStreak >= 3)
                {
                    // 计数器存在但恒为 0：平台没有真实功耗计，别拿它当数据
                    PlatformMw = null;
                }
            }
            catch
            {
                _platform.Dispose();
                _platform = null;
                PlatformMw = null;
            }
        }

        private void ReadDram()
        {
            if (_dram == null) return;
            try
            {
                float v = _dram.NextValue();
                if (v >= 100 && v <= 300000) DramMw = v;
                else DramMw = null;
            }
            catch
            {
                _dram.Dispose();
                _dram = null;
                DramMw = null;
            }
        }

        private void ReadBattery()
        {
            Native.SYSTEM_POWER_STATUS sps;
            if (Native.GetSystemPowerStatus(out sps))
            {
                AcOnline = sps.ACLineStatus == 1;
                BatteryPresent = sps.BatteryFlag != 128 && sps.BatteryFlag != 255;
                if (sps.BatteryLifePercent <= 100) BatteryPercent = sps.BatteryLifePercent;
            }

            Native.SYSTEM_BATTERY_STATE st;
            int size = Marshal.SizeOf(typeof(Native.SYSTEM_BATTERY_STATE));
            if (Native.CallNtPowerInformation(Native.PowerInformationLevel_SystemBatteryState,
                    IntPtr.Zero, 0, out st, (uint)size) != 0)
                return;

            AcOnline = st.AcOnLine != 0;
            Charging = st.Charging != 0;
            Discharging = st.Discharging != 0;
            BatteryPresent = st.BatteryPresent != 0;

            // 坑：SYSTEM_BATTERY_STATE.Rate 文档写的是 ULONG，但固件在放电时给的是
            // 补码负数（例如 -11536 表示放电 11.5 W），当成无符号读会变成 42 亿毫瓦，
            // UI 上就会显示 4294957.2 W。这里按有符号解释再取绝对值。
            int rateSigned = unchecked((int)st.Rate);
            double rateMw = Math.Abs((double)rateSigned);

            // 合理范围：笔记本整机 0~300 W。超出的都是脏值（0xFFFFFFFF 之类的哨兵）。
            if (rateMw > 300000) rateMw = 0;

            if (rateMw >= 100 && (st.Discharging != 0 || st.Charging != 0))
                BatteryMw = rateMw;
            else
                BatteryMw = null;
        }

        /// <summary>在性能计数器分类中按偏好挑一个实例。</summary>
        private static PerformanceCounter CreateCounter(
            string category, string counter, string[] preferred, string[] avoid, bool allowFallback)
        {
            try
            {
                PerformanceCounterCategory cat = new PerformanceCounterCategory(category);
                string[] names = cat.GetInstanceNames();
                if (names == null || names.Length == 0) return null;

                string pick = null;
                for (int p = 0; p < preferred.Length && pick == null; p++)
                {
                    for (int i = 0; i < names.Length; i++)
                    {
                        if (names[i].IndexOf(preferred[p], StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            pick = names[i];
                            break;
                        }
                    }
                }

                if (pick == null && allowFallback)
                {
                    for (int i = 0; i < names.Length; i++)
                    {
                        bool skip = false;
                        for (int a = 0; a < avoid.Length; a++)
                            if (names[i].IndexOf(avoid[a], StringComparison.OrdinalIgnoreCase) >= 0) { skip = true; break; }
                        if (!skip) { pick = names[i]; break; }
                    }
                }
                if (pick == null) return null;

                PerformanceCounter pc = new PerformanceCounter(category, counter, pick, true);
                pc.NextValue(); // 预热一次：速率型计数器首读通常为 0
                return pc;
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            if (_cpu != null) { _cpu.Dispose(); _cpu = null; }
            if (_platform != null) { _platform.Dispose(); _platform = null; }
            if (_dram != null) { _dram.Dispose(); _dram = null; }
            _gpu.Dispose();
        }
    }
}
