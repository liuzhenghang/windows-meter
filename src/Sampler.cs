using System;
using System.Threading;

namespace TaskbarMeter
{
    /// <summary>后台 1 Hz 采样，把网络与功耗合成为一个 Sample。</summary>
    internal sealed class Sampler : IDisposable
    {
        private readonly Settings _settings;
        private readonly NetworkMonitor _net = new NetworkMonitor();
        private readonly PowerMonitor _power = new PowerMonitor();
        private Timer _timer;

        public event EventHandler<Sample> Updated;

        public Sampler(Settings settings)
        {
            _settings = settings;
            _power.Initialize();
        }

        public PowerMonitor Power { get { return _power; } }

        public void Start()
        {
            _net.Poll();
            _power.Poll();
            _timer = new Timer(Tick, null, 1000, 1000);
        }

        private int _ticks;
        private bool _lastAcSeen;
        private bool _hasAcSeen;
        private bool _settling;
        private double? _settleRate;
        private DateTime _settleAt;
        private bool _modeLogged;

        private void Tick(object state)
        {
            try
            {
                _net.Poll();
                _power.Poll();
                _ticks++;

                Sample s = Build();
                EventHandler<Sample> handler = Updated;
                if (handler != null) handler(this, s);
            }
            catch (Exception ex)
            {
                // 采样失败不能让常驻进程挂掉
                if (_ticks < 5) Log.Error("Sampler.Tick", ex);
            }
        }

        private static string Fmt(double? v)
        {
            return v.HasValue ? v.Value.ToString("0") : "-";
        }

        private Sample Build()
        {
            bool hasBattery = DetermineHasBattery();
            if (!_modeLogged)
            {
                _modeLogged = true;
                Log.Write("device: " + (hasBattery ? "laptop" : "desktop") + " (mode=" + _settings.DeviceMode +
                          ") cpu=" + Fmt(_power.CpuMw) + " platform=" + Fmt(_power.PlatformMw) +
                          " dram=" + Fmt(_power.DramMw) + " gpu=" + Fmt(_power.GpuMw) +
                          " battery=" + Fmt(_power.BatteryMw));
            }

            // 供电状态翻转时，后面 20 秒逐秒记录原始读数：
            // 用来区分"是机器真这么耗电"还是"固件/ACPI 还没更新"。
            bool acRaw = _power.AcOnline;
            if (!hasBattery)
            {
                // 台式机没有电池，不需要也不是"电池数据还在缓存"的状态
                _hasAcSeen = true;
                _lastAcSeen = acRaw;
                _settling = false;
            }
            else if (!_hasAcSeen)
            {
                _hasAcSeen = true;
                _lastAcSeen = acRaw;
            }
            else if (acRaw != _lastAcSeen)
            {
                _lastAcSeen = acRaw;

                // 刚切换时固件上报的电池功率是切换前的缓存值（本机实测能冻住 20 秒），
                // 记下这个值，等它真正变化了才认为数据可信。
                _settleRate = _power.BatteryMw;
                _settleAt = DateTime.UtcNow;
                _settling = true;

                Log.Write("POWER FLIP ac=" + (acRaw ? 1 : 0) +
                          " chg=" + (_power.Charging ? 1 : 0) + " dis=" + (_power.Discharging ? 1 : 0) +
                          " rate=" + Fmt(_power.BatteryMw) + " meter=" + Fmt(_power.PlatformMw) +
                          " cpu=" + Fmt(_power.CpuMw));
            }

            // 结算判定：电池功率与切换那一刻不同了（或超时），才算新数据
            if (hasBattery && _settling)
            {
                bool changed = (_settleRate.HasValue != _power.BatteryMw.HasValue)
                    || (_settleRate.HasValue && _power.BatteryMw.HasValue &&
                        Math.Abs(_settleRate.Value - _power.BatteryMw.Value) >= 200);
                double elapsed = (DateTime.UtcNow - _settleAt).TotalSeconds;
                if (changed || elapsed > 30)
                {
                    _settling = false;
                    Log.Write("battery rate settled after " + elapsed.ToString("0.0") + "s -> " +
                              Fmt(_power.BatteryMw) + " mW (flip was " + Fmt(_settleRate) + " mW)");
                }
            }

            Sample s = new Sample();
            s.Settling = hasBattery && _settling;
            s.DownBps = _net.DownBps;
            s.UpBps = _net.UpBps;
            s.BatteryPercent = _power.BatteryPercent;

            PowerInputs inputs = new PowerInputs();
            inputs.HasBattery = hasBattery;
            inputs.AcMode = _power.AcOnline;
            inputs.Charging = _power.Charging;
            inputs.Discharging = _power.Discharging;
            inputs.BatteryMw = _power.BatteryMw;
            inputs.CpuMw = _power.CpuMw;
            inputs.PlatformMw = _power.PlatformMw;
            inputs.DramMw = _power.DramMw;
            inputs.GpuMw = _power.GpuMw;
            inputs.PlatformSourceName = _power.PlatformSourceName;
            inputs.BaselineMw = _settings.BaselineMw;
            inputs.BaselineCalibrated = _settings.BaselineCalibrated;
            inputs.PowerMode = _settings.PowerMode;

            PowerCalculator.Fill(s, inputs);
            s.PowerParts = BuildPowerParts(hasBattery);

            return s;
        }

        private bool DetermineHasBattery()
        {
            if (_settings.DeviceMode == "desktop") return false;
            if (_settings.DeviceMode == "laptop") return true;
            return _power.BatteryPresent;
        }

        /// <summary>供功耗悬浮面板展示的硬件明细。</summary>
        private System.Collections.Generic.List<PowerPart> BuildPowerParts(bool hasBattery)
        {
            var parts = new System.Collections.Generic.List<PowerPart>();

            if (hasBattery && _power.BatteryMw.HasValue)
            {
                PowerPart battery = new PowerPart();
                battery.Label = "电池";
                battery.Mw = _power.BatteryMw.Value;
                battery.Charging = _power.Charging;
                battery.Discharging = _power.Discharging;
                battery.Kind = PowerPartKind.Battery;
                parts.Add(battery);
            }
            if (_power.CpuMw.HasValue)
            {
                PowerPart cpu = new PowerPart();
                cpu.Label = "CPU 封装";
                cpu.Mw = _power.CpuMw.Value;
                cpu.Kind = PowerPartKind.Cpu;
                parts.Add(cpu);
            }
            if (_power.GpuMw.HasValue)
            {
                PowerPart gpu = new PowerPart();
                gpu.Label = "GPU";
                gpu.Mw = _power.GpuMw.Value;
                gpu.Kind = PowerPartKind.Gpu;
                parts.Add(gpu);
            }
            if (_power.DramMw.HasValue)
            {
                PowerPart dram = new PowerPart();
                dram.Label = "内存";
                dram.Mw = _power.DramMw.Value;
                dram.Kind = PowerPartKind.Dram;
                parts.Add(dram);
            }
            // 台式机的 PlatformMw 已经被当作输入总功率显示在顶部，这里不再重复一行
            if (hasBattery && _power.PlatformMw.HasValue)
            {
                PowerPart platform = new PowerPart();
                platform.Label = "平台功耗计";
                platform.Mw = _power.PlatformMw.Value;
                platform.Kind = PowerPartKind.Platform;
                parts.Add(platform);
            }
            if (hasBattery && _settings.PowerMode != "cpu" && _settings.BaselineCalibrated && _settings.BaselineMw > 0)
            {
                PowerPart baseline = new PowerPart();
                baseline.Label = "其他硬件（标定）";
                baseline.Mw = _settings.BaselineMw;
                baseline.Kind = PowerPartKind.Baseline;
                parts.Add(baseline);
            }
            return parts;
        }

        public void Dispose()
        {
            if (_timer != null) { _timer.Dispose(); _timer = null; }
            _power.Dispose();
        }
    }
}
