using System;
using System.Collections.Generic;

namespace TaskbarMeter
{
    internal enum PowerPartKind
    {
        Cpu,
        Gpu,
        Dram,
        Platform,
        Battery,
        Baseline
    }

    /// <summary>提示面板里的一行硬件功耗。</summary>
    internal sealed class PowerPart
    {
        public string Label;
        public double Mw;
        public bool Charging;
        public bool Discharging;
        public PowerPartKind Kind;
    }

    /// <summary>一次采样结果（1 秒刷新一次）。</summary>
    internal sealed class Sample
    {
        public double DownBps;
        public double UpBps;

        /// <summary>是否接着电源。</summary>
        public bool AcMode;

        /// <summary>本机是否有电池（笔记本=true，台式机=false）。</summary>
        public bool HasBattery = true;

        // ---------- 离电：单行，整机功率 ----------
        /// <summary>离电时为整机功率（电池放电实测），接电时为输入功率（可能含估算）。</summary>
        public double? TotalMw;
        public bool Estimated;
        public string PowerLabel;

        // ---------- 接电：两行 ----------
        /// <summary>适配器输入功率。null = 读不到。</summary>
        public double? InputMw;
        public bool InputEstimated;

        /// <summary>电池充放电功率（正值，方向看 BatteryCharging）。</summary>
        public double? BatteryRowMw;
        public bool BatteryCharging;
        public bool BatteryDischarging;

        /// <summary>接电时的系统自身耗电（不含充电），用于提示条拆解。</summary>
        public double? SysLoadMw;

        /// <summary>
        /// 供电刚切换、固件上报的电池功率还是缓存值（本机约 10~30 秒才刷新）时为 true。
        /// 此时界面显示 … 而不是一个明知过期的瓦数。
        /// </summary>
        public bool Settling;

        // ---------- 明细（给提示条用） ----------
        public double? CpuMw;
        public double? GpuMw;
        public double? DramMw;
        public double? BatteryMw;
        public int BatteryPercent;
        public string SourceText = "未知";

        /// <summary>功耗悬浮面板的硬件明细。</summary>
        public List<PowerPart> PowerParts = new List<PowerPart>();

        public string TooltipText()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("↑ " + FormatRate(UpBps) + "       ↓ " + FormatRate(DownBps));

            if (AcMode && HasBattery)
            {
                sb.AppendLine("电源输入：" + FormatPower(InputMw, InputEstimated) + (InputEstimated ? "（估算）" : "（实测）"));
                if (SysLoadMw.HasValue)
                    sb.AppendLine("  系统负载：" + (SysLoadMw.Value / 1000.0).ToString("0.0") + " W（不含充电）");
                sb.AppendLine("  电池：" + (BatteryRowMw.HasValue
                    ? (BatteryCharging ? "充电 +" : "放电 −") + (BatteryRowMw.Value / 1000.0).ToString("0.0") + " W"
                    : "--"));
            }
            else if (!HasBattery)
            {
                string label = PowerLabel == "AC" ? "输入总功率"
                    : PowerLabel == "CPU" ? "CPU 封装"
                    : PowerLabel == "GPU" ? "GPU"
                    : PowerLabel == "合计" ? "总功耗" : "功耗";
                sb.AppendLine(label + "：" + FormatPower(TotalMw, Estimated) + "（台式机，未检测到电池）");
            }
            else
            {
                sb.AppendLine("整机功耗：" + FormatPower(TotalMw, Estimated) + (Estimated ? "（估算）" : "（电池放电实测）"));
            }

            sb.AppendLine("来源：" + SourceText);
            if (Settling) sb.AppendLine("供电刚切换，电池功率是固件缓存值，约 10~30 秒才刷新");
            if (CpuMw.HasValue) sb.AppendLine("CPU 封装：" + (CpuMw.Value / 1000.0).ToString("0.00") + " W");
            if (GpuMw.HasValue) sb.AppendLine("GPU：" + (GpuMw.Value / 1000.0).ToString("0.00") + " W");
            if (DramMw.HasValue) sb.AppendLine("内存：" + (DramMw.Value / 1000.0).ToString("0.00") + " W");
            sb.AppendLine(HasBattery
                ? (AcMode ? "供电：交流电，电池 " + BatteryPercent + "%" : "供电：电池 " + BatteryPercent + "%")
                : "供电：台式机（未检测到电池）");
            return sb.ToString();
        }

        public static string FormatPower(double? mw, bool estimated)
        {
            if (!mw.HasValue) return "--";
            return (estimated ? "≈" : "") + (mw.Value / 1000.0).ToString("0.0") + " W";
        }

        /// <summary>网速显示：与系统托盘常见写法一致，用 KB/s、MB/s、GB/s。</summary>
        public static string FormatRate(double bps)
        {
            if (bps < 0) bps = 0;
            if (bps >= 1024.0 * 1024 * 1024) return (bps / (1024.0 * 1024 * 1024)).ToString("0.00") + " GB/s";
            if (bps >= 1024.0 * 1024) return (bps / (1024.0 * 1024)).ToString("0.0") + " MB/s";
            if (bps >= 1024.0) return (bps / 1024.0).ToString("0.0") + " KB/s";
            return bps.ToString("0") + " B/s";
        }
    }
}
