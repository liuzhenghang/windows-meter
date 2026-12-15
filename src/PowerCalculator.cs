using System;

namespace TaskbarMeter
{
    /// <summary>功耗计算的原始输入（与采集器解耦，方便测试）。</summary>
    internal sealed class PowerInputs
    {
        public bool HasBattery;
        public bool AcMode;
        public bool Charging;
        public bool Discharging;

        public double? BatteryMw;
        public double? CpuMw;
        public double? PlatformMw;
        public double? DramMw;
        public double? GpuMw;

        public string PlatformSourceName;
        public int BaselineMw;
        public bool BaselineCalibrated;

        /// <summary>auto | cpu</summary>
        public string PowerMode = "auto";
    }

    /// <summary>
    /// 功耗口径。
    ///
    /// 有电池（笔记本）：保持原有策略——
    ///   离电 = 电池放电功率（整机直流侧实测）；接电 = 系统负载 + 电池净功率。
    ///
    /// 无电池（台式机）：
    ///   1. 优先读输入总功率（Power Meter 整机功耗计）；
    ///   2. 没有功耗计就汇聚所有可读硬件（CPU 封装 + GPU + 内存），标记估算；
    ///   3. 功耗显示设为 cpu 时只显示 CPU 封装。
    ///
    /// 全部读不到就返回 null，UI 显示 "--"，绝不编数字。
    /// </summary>
    internal static class PowerCalculator
    {
        public static void Fill(Sample s, PowerInputs p)
        {
            s.HasBattery = p.HasBattery;
            s.AcMode = p.AcMode;
            s.CpuMw = p.CpuMw;
            s.GpuMw = p.GpuMw;
            s.DramMw = p.DramMw;
            s.BatteryMw = p.BatteryMw;
            s.BatteryCharging = p.Charging;
            s.BatteryDischarging = p.Discharging;

            // 每次都是新 Sample，这里显式清空，测试里复用同一个对象也不会串
            s.TotalMw = null;
            s.Estimated = false;
            s.InputMw = null;
            s.InputEstimated = false;
            s.SysLoadMw = null;
            s.BatteryRowMw = null;
            s.PowerLabel = null;
            s.SourceText = "无可用功耗数据源";

            if (p.HasBattery) FillBatteryMachine(s, p);
            else FillDesktop(s, p);

            // 最后一道闸：任何来源给出荒唐值都当作没有，绝不往 UI 上送 429 万瓦
            if (s.TotalMw.HasValue && (s.TotalMw.Value < 0 || s.TotalMw.Value > 300000))
            {
                Log.Write("suspicious total=" + s.TotalMw.Value.ToString("0") + " mW from " + s.SourceText + ", dropped");
                s.TotalMw = null;
                s.PowerLabel = null;
                s.SourceText = "功耗读数异常，已忽略";
            }
            if (s.InputMw.HasValue && (s.InputMw.Value < 0 || s.InputMw.Value > 300000))
            {
                s.InputMw = null;
                s.SourceText = "输入功率读数异常，已忽略";
            }
        }

        // ---------------- 有电池：原有逻辑，一字不改行为 ----------------

        private static void FillBatteryMachine(Sample s, PowerInputs p)
        {
            if (p.AcMode)
            {
                // 接电：本机没有「适配器输入功率计」（Power Meter 接电时读 0），
                // 所以输入功率只能这样算：
                //     输入 = 系统自身耗电 + 电池净功率(充电为正/放电为负)
                // 系统自身耗电优先取平台功耗计（台式机上它就是整机），否则用 CPU 封装 + 标定基线。
                s.BatteryRowMw = p.BatteryMw;

                double? sysLoad = null;
                bool sysEstimated = false;
                if (p.PlatformMw.HasValue)
                {
                    sysLoad = p.PlatformMw.Value;
                }
                else if (p.CpuMw.HasValue)
                {
                    sysLoad = p.CpuMw.Value + (p.BaselineCalibrated ? p.BaselineMw : 0);
                    sysEstimated = true;
                }
                s.SysLoadMw = sysLoad;

                double netBattery = 0;
                if (p.BatteryMw.HasValue)
                {
                    if (p.Charging) netBattery = p.BatteryMw.Value;
                    else if (p.Discharging) netBattery = -p.BatteryMw.Value;
                }

                if (sysLoad.HasValue)
                {
                    double input = sysLoad.Value + netBattery;
                    if (input < 0) input = 0;
                    s.InputMw = input;
                    // 含充电功率时没算适配器转换损耗，标 ≈
                    s.InputEstimated = sysEstimated || netBattery > 0;
                    s.SourceText = sysEstimated
                        ? (p.BaselineCalibrated
                            ? "CPU 封装 + 标定基线 + 电池功率（估算）"
                            : "CPU 封装 + 电池功率（未标定基线，偏低）")
                        : "平台功耗计 + 电池功率";
                }
                else
                {
                    s.InputMw = null;
                    s.SourceText = "本机读不到适配器输入功率";
                }

                s.TotalMw = s.InputMw;
                s.Estimated = s.InputEstimated;
                return;
            }

            // 离电：整机就是电池放电功率，单行显示
            // 自相矛盾保护：已经离电却还报"正在充电"，说明 ACPI 还没更新完，
            // 这个充电功率不能当整机功耗用（否则会显示充电那 30 多瓦）。
            bool batteryUsable = p.BatteryMw.HasValue && p.BatteryMw.Value > 500;
            if (batteryUsable && p.Charging)
            {
                Log.Write("inconsistent: ac=0 charging=1 rate=" + p.BatteryMw.Value.ToString("0") +
                          " mW, ignored as total (transition)");
                batteryUsable = false;
            }

            if (batteryUsable)
            {
                s.TotalMw = p.BatteryMw.Value;
                s.Estimated = false;
                s.SourceText = "电池放电功率（整机直流侧实测）";
            }
            else if (p.PlatformMw.HasValue)
            {
                s.TotalMw = p.PlatformMw.Value;
                s.Estimated = false;
                s.SourceText = "平台功耗计 " + p.PlatformSourceName;
            }
            else if (p.CpuMw.HasValue)
            {
                if (p.PowerMode != "cpu" && p.BaselineCalibrated)
                {
                    s.TotalMw = p.CpuMw.Value + p.BaselineMw;
                    s.Estimated = true;
                    s.SourceText = "CPU 封装 + 标定基线 " + (p.BaselineMw / 1000.0).ToString("0.0") + " W（估算）";
                }
                else
                {
                    s.TotalMw = p.CpuMw.Value;
                    s.Estimated = false;
                    s.PowerLabel = "CPU";
                    s.SourceText = "CPU 封装功耗（基线未标定）";
                }
            }
        }

        // ---------------- 无电池：台式机 ----------------

        private static void FillDesktop(Sample s, PowerInputs p)
        {
            s.BatteryRowMw = null;
            s.InputMw = null;
            s.InputEstimated = false;
            s.SysLoadMw = null;

            if (p.PowerMode == "cpu")
            {
                if (p.CpuMw.HasValue)
                {
                    s.TotalMw = p.CpuMw.Value;
                    s.Estimated = false;
                    s.PowerLabel = "CPU";
                    s.SourceText = "CPU 封装功耗（台式机）";
                }
                return;
            }

            // 1. 输入总功率计
            if (p.PlatformMw.HasValue)
            {
                s.TotalMw = p.PlatformMw.Value;
                s.Estimated = false;
                s.PowerLabel = "AC";
                s.InputMw = p.PlatformMw.Value;
                s.InputEstimated = false;
                s.SourceText = "输入总功率（" +
                               (string.IsNullOrEmpty(p.PlatformSourceName) ? "平台功耗计" : p.PlatformSourceName) + "）";
                return;
            }

            // 2. 汇聚所有可读硬件
            double sum = 0;
            int count = 0;
            string singleLabel = null;
            var names = new System.Text.StringBuilder();

            if (p.CpuMw.HasValue && p.CpuMw.Value > 0)
            {
                sum += p.CpuMw.Value;
                count++;
                singleLabel = "CPU";
                AppendName(names, "CPU");
            }
            if (p.GpuMw.HasValue && p.GpuMw.Value > 0)
            {
                sum += p.GpuMw.Value;
                count++;
                singleLabel = "GPU";
                AppendName(names, "GPU");
            }
            if (p.DramMw.HasValue && p.DramMw.Value > 0)
            {
                sum += p.DramMw.Value;
                count++;
                singleLabel = "内存";
                AppendName(names, "内存");
            }

            if (count == 0) return;

            if (count == 1)
            {
                // 只读得到一个部件：老实显示它是谁，不冒充整机
                s.TotalMw = sum;
                s.Estimated = false;
                s.PowerLabel = singleLabel;
                s.SourceText = singleLabel == "CPU"
                    ? "CPU 封装功耗（无整机功耗计）"
                    : singleLabel == "GPU"
                        ? "GPU 功耗（无整机功耗计）"
                        : "内存功耗（无整机功耗计）";
                return;
            }

            s.TotalMw = sum;
            s.Estimated = true;       // 主板/硬盘/风扇等没有传感器，只能标估算
            s.PowerLabel = "合计";
            s.SourceText = "硬件合计：" + names + "（其余硬件无传感器）";
        }

        private static void AppendName(System.Text.StringBuilder sb, string name)
        {
            if (sb.Length > 0) sb.Append(" + ");
            sb.Append(name);
        }
    }
}
