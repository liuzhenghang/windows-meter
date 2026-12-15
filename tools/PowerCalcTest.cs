using System;
using TaskbarMeter;

internal static class PowerCalcTest
{
    private static int _fail;
    private static int _pass;

    private static void Eq<T>(string name, T actual, T expected)
    {
        if (object.Equals(actual, expected))
        {
            _pass++;
        }
        else
        {
            _fail++;
            Console.WriteLine("FAIL " + name + ": expected [" + expected + "] got [" + actual + "]");
        }
    }

    private static PowerInputs Laptop()
    {
        PowerInputs p = new PowerInputs();
        p.HasBattery = true;
        p.PowerMode = "auto";
        return p;
    }

    private static PowerInputs Desktop()
    {
        PowerInputs p = new PowerInputs();
        p.HasBattery = false;
        p.AcMode = true;
        p.PowerMode = "auto";
        return p;
    }

    public static int Main()
    {
        Log.Enabled = false;
        Sample s;
        PowerInputs p;

        // ---- 笔记本，保持旧策略 ----
        p = Laptop();
        p.AcMode = true;
        p.CpuMw = 8000;
        p.BaselineMw = 6000;
        p.BaselineCalibrated = true;
        p.BatteryMw = 20000;
        p.Charging = true;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("L-AC-cpu total", s.TotalMw, (double?)34000);
        Eq("L-AC-cpu input", s.InputMw, (double?)34000);
        Eq("L-AC-cpu estimated", s.Estimated, true);
        Eq("L-AC-cpu sysload", s.SysLoadMw, (double?)14000);
        Eq("L-AC-cpu source", s.SourceText, "CPU 封装 + 标定基线 + 电池功率（估算）");

        p = Laptop();
        p.AcMode = true;
        p.PlatformMw = 15000;
        p.PlatformSourceName = "Power Meter / power meter (0)";
        p.BatteryMw = 20000;
        p.Charging = true;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("L-AC-plat charging total", s.TotalMw, (double?)35000);
        Eq("L-AC-plat charging estimated", s.Estimated, true);
        Eq("L-AC-plat charging source", s.SourceText, "平台功耗计 + 电池功率");

        p = Laptop();
        p.AcMode = true;
        p.PlatformMw = 15000;
        p.BatteryMw = 5000;
        p.Discharging = true;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("L-AC-plat discharging total", s.TotalMw, (double?)10000);
        Eq("L-AC-plat discharging estimated", s.Estimated, false);

        p = Laptop();
        p.AcMode = true;
        p.PlatformMw = 5000;
        p.BatteryMw = 8000;
        p.Discharging = true;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("L-AC negative clamp", s.TotalMw, (double?)0);
        Eq("L-AC negative clamp estimated", s.Estimated, false);

        p = Laptop();
        p.AcMode = true;
        p.CpuMw = 8000;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("L-AC no platform no battery total", s.TotalMw, (double?)8000);
        Eq("L-AC no platform no battery source", s.SourceText, "CPU 封装 + 电池功率（未标定基线，偏低）");

        p = Laptop();
        p.AcMode = true;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("L-AC nothing total", s.TotalMw, (double?)null);
        Eq("L-AC nothing source", s.SourceText, "本机读不到适配器输入功率");

        p = Laptop();
        p.AcMode = false;
        p.BatteryMw = 16680;
        p.Discharging = true;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("L-DC battery total", s.TotalMw, (double?)16680);
        Eq("L-DC battery estimated", s.Estimated, false);
        Eq("L-DC battery source", s.SourceText, "电池放电功率（整机直流侧实测）");

        p = Laptop();
        p.AcMode = false;
        p.BatteryMw = 400;
        p.PlatformMw = 12000;
        p.PlatformSourceName = "Power Meter / power meter (0)";
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("L-DC tiny battery fallback platform", s.TotalMw, (double?)12000);
        Eq("L-DC tiny battery source", s.SourceText, "平台功耗计 Power Meter / power meter (0)");

        p = Laptop();
        p.AcMode = false;
        p.Charging = true;       // ac=0 却报充电：自相矛盾保护
        p.BatteryMw = 30000;
        p.CpuMw = 7000;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("L-DC inconsistent charging ignored", s.TotalMw, (double?)7000);
        Eq("L-DC inconsistent label", s.PowerLabel, "CPU");
        Eq("L-DC inconsistent estimated", s.Estimated, false);

        p = Laptop();
        p.AcMode = false;
        p.CpuMw = 7000;
        p.BaselineMw = 5000;
        p.BaselineCalibrated = true;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("L-DC cpu+baseline total", s.TotalMw, (double?)12000);
        Eq("L-DC cpu+baseline estimated", s.Estimated, true);
        Eq("L-DC cpu+baseline source", s.SourceText, "CPU 封装 + 标定基线 5.0 W（估算）");

        p = Laptop();
        p.AcMode = false;
        p.CpuMw = 7000;
        p.BaselineMw = 5000;
        p.BaselineCalibrated = true;
        p.PowerMode = "cpu";
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("L-DC cpu mode total", s.TotalMw, (double?)7000);
        Eq("L-DC cpu mode label", s.PowerLabel, "CPU");
        Eq("L-DC cpu mode estimated", s.Estimated, false);
        Eq("L-DC cpu mode source", s.SourceText, "CPU 封装功耗（基线未标定）");

        // ---- 台式机 ----
        p = Desktop();
        p.PlatformMw = 95000;
        p.PlatformSourceName = "Power Meter / power meter (0)";
        p.CpuMw = 30000;
        p.GpuMw = 40000;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("D-platform total", s.TotalMw, (double?)95000);
        Eq("D-platform estimated", s.Estimated, false);
        Eq("D-platform label", s.PowerLabel, "AC");
        Eq("D-platform input", s.InputMw, (double?)95000);
        Eq("D-platform source", s.SourceText, "输入总功率（Power Meter / power meter (0)）");
        Eq("D-platform hasbattery", s.HasBattery, false);

        p = Desktop();
        p.CpuMw = 30000;
        p.GpuMw = 50000;
        p.DramMw = 6000;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("D-sum total", s.TotalMw, (double?)86000);
        Eq("D-sum estimated", s.Estimated, true);
        Eq("D-sum label", s.PowerLabel, "合计");
        Eq("D-sum source", s.SourceText, "硬件合计：CPU + GPU + 内存（其余硬件无传感器）");
        Eq("D-sum input", s.InputMw, (double?)null);

        p = Desktop();
        p.CpuMw = 30000;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("D-cpu total", s.TotalMw, (double?)30000);
        Eq("D-cpu estimated", s.Estimated, false);
        Eq("D-cpu label", s.PowerLabel, "CPU");
        Eq("D-cpu source", s.SourceText, "CPU 封装功耗（无整机功耗计）");

        p = Desktop();
        p.GpuMw = 50000;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("D-gpu total", s.TotalMw, (double?)50000);
        Eq("D-gpu label", s.PowerLabel, "GPU");
        Eq("D-gpu source", s.SourceText, "GPU 功耗（无整机功耗计）");

        p = Desktop();
        p.DramMw = 6000;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("D-dram total", s.TotalMw, (double?)6000);
        Eq("D-dram label", s.PowerLabel, "内存");
        Eq("D-dram source", s.SourceText, "内存功耗（无整机功耗计）");

        p = Desktop();
        p.PlatformMw = 95000;
        p.PlatformSourceName = "Power Meter / power meter (0)";
        p.CpuMw = 30000;
        p.PowerMode = "cpu";
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("D-cpu mode total", s.TotalMw, (double?)30000);
        Eq("D-cpu mode label", s.PowerLabel, "CPU");
        Eq("D-cpu mode source", s.SourceText, "CPU 封装功耗（台式机）");
        Eq("D-cpu mode input", s.InputMw, (double?)null);

        p = Desktop();
        p.CpuMw = 30000;
        p.GpuMw = 50000;
        p.PowerMode = "cpu";
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("D-cpu mode ignores gpu", s.TotalMw, (double?)30000);

        p = Desktop();
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("D-nothing total", s.TotalMw, (double?)null);
        Eq("D-nothing source", s.SourceText, "无可用功耗数据源");
        Eq("D-nothing input", s.InputMw, (double?)null);

        p = Desktop();
        p.CpuMw = 0;
        p.GpuMw = 0;
        p.DramMw = 0;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("D-zero components", s.TotalMw, (double?)null);

        p = Desktop();
        p.PlatformMw = 400000;
        p.PlatformSourceName = "Power Meter / power meter (0)";
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("D-sanity total dropped", s.TotalMw, (double?)null);
        Eq("D-sanity input dropped", s.InputMw, (double?)null);
        Eq("D-sanity label cleared", s.PowerLabel, (string)null);
        Eq("D-sanity source", s.SourceText, "输入功率读数异常，已忽略");

        p = Laptop();
        p.AcMode = false;
        p.CpuMw = 8000;
        p.BaselineMw = 9000;
        p.BaselineCalibrated = false;
        s = new Sample();
        PowerCalculator.Fill(s, p);
        Eq("L-DC uncalibrated source", s.SourceText, "CPU 封装功耗（基线未标定）");

        Console.WriteLine("PowerCalcTest: " + _pass + " passed, " + _fail + " failed");
        return _fail == 0 ? 0 : 1;
    }
}
