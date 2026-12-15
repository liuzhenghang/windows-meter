using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;

namespace TaskbarMeter
{
    /// <summary>极简 ini 配置。故意不用 JSON，方便用户直接记事本改。</summary>
    internal sealed class Settings
    {
        private readonly Dictionary<string, string> _values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string FilePath { get; private set; }

        // ---------- 常规 ----------
        public bool ShowNet = true;
        public bool ShowPower = true;

        /// <summary>auto | one-line | two-line</summary>
        public string Layout = "auto";

        /// <summary>
        /// overlay：顶层覆盖窗口（Win11 XAML 任务栏下的唯一可行方案，默认）
        /// child  ：SetParent 挂到任务栏当子窗口（Win10 可用，Win11 多半会被 XAML 内容盖住）
        /// </summary>
        public string DockMode = "overlay";

        /// <summary>相对「紧贴托盘左边界」的水平偏移，正值向右。</summary>
        public int OffsetPx = 0;

        /// <summary>与三角按钮之间留的空隙。</summary>
        public int GapPx = 12;

        public float FontSizePt = 10f;

        /// <summary>
        /// 插电且没有平台功耗计时用来补足"非 CPU 部分"的基线（毫瓦）。
        /// 默认值只是占位；BaselineCalibrated=false 时程序不会拿它编整机功耗，
        /// 而是老实显示 CPU 封装功耗。
        /// </summary>
        public int BaselineMw = 9000;

        /// <summary>是否已用电池放电功率标定过基线。</summary>
        public bool BaselineCalibrated = false;

        /// <summary>auto（有标定则估算整机，否则只显示 CPU）| cpu（永远只显示 CPU 封装）</summary>
        public string PowerMode = "auto";

        /// <summary>
        /// auto（默认，按是否检测到电池自动判断）| desktop（强制按无电池台式机处理）| laptop（强制按笔记本处理）。
        /// 主要是给检测异常（比如带 UPS 电池的系统）或调试用。
        /// </summary>
        public string DeviceMode = "auto";

        /// <summary>transparent（默认，逐像素透明）| sampled（从任务栏取色铺底）</summary>
        public string Background = "transparent";

        /// <summary>兼容旧键 sample_background：true 等价于 background=sampled</summary>
        public bool SampleBackground = false;

        // ---------- 颜色 ----------
        public Color TextLight = Color.FromArgb(0x1B, 0x1B, 0x1B);
        public Color TextDark = Color.FromArgb(0xF5, 0xF5, 0xF5);

        /// <summary>上行（↑）颜色，参考样式：橙</summary>
        public Color UpColor = Color.FromArgb(0xF0, 0x85, 0x0C);

        /// <summary>下行（↓）颜色，参考样式：绿</summary>
        public Color DownColor = Color.FromArgb(0x1F, 0x9E, 0x4A);

        /// <summary>接电时电池充电颜色（绿）</summary>
        public Color BatteryChargeColor = Color.FromArgb(0x1F, 0x9E, 0x4A);

        /// <summary>接电时电池放电颜色（红）</summary>
        public Color BatteryDischargeColor = Color.FromArgb(0xE0, 0x31, 0x31);

        /// <summary>neutral（默认，跟随主题文字色）| level（按功耗区间变色）</summary>
        public string PowerColorMode = "neutral";

        public Color PowerLow = Color.FromArgb(0x2E, 0x9E, 0x44);
        public Color PowerMid = Color.FromArgb(0xE8, 0x59, 0x0C);
        public Color PowerHigh = Color.FromArgb(0xE0, 0x31, 0x31);
        public int PowerMidW = 25;
        public int PowerHighW = 45;

        public static Settings Load()
        {
            var s = new Settings();
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TaskbarMeter");
            s.FilePath = System.IO.Path.Combine(dir, "settings.ini");

            try
            {
                if (!File.Exists(s.FilePath))
                {
                    s.Save();
                    return s;
                }
                foreach (string raw in File.ReadAllLines(s.FilePath, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';' || line[0] == '[') continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    s._values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
            }
            catch { /* 读不到就用默认值 */ }

            s.ShowNet = s.GetBool("show_net", s.ShowNet);
            s.ShowPower = s.GetBool("show_power", s.ShowPower);
            s.Layout = s.GetString("layout", s.Layout);
            s.DockMode = s.GetString("dock_mode", s.DockMode);
            s.OffsetPx = s.GetInt("offset_px", s.OffsetPx);
            s.GapPx = s.GetInt("gap_px", s.GapPx);
            s.FontSizePt = (float)s.GetInt("font_size_pt_x10", (int)(s.FontSizePt * 10)) / 10f;
            s.BaselineMw = s.GetInt("baseline_mw", s.BaselineMw);
            s.BaselineCalibrated = s.GetBool("baseline_calibrated", s.BaselineCalibrated);
            s.PowerMode = s.GetString("power_mode", s.PowerMode).ToLowerInvariant();
            s.DeviceMode = s.GetString("device_mode", s.DeviceMode).ToLowerInvariant();
            if (s.DeviceMode != "auto" && s.DeviceMode != "desktop" && s.DeviceMode != "laptop") s.DeviceMode = "auto";
            s.SampleBackground = s.GetBool("sample_background", s.SampleBackground);
            s.Background = s.GetString("background", s.SampleBackground ? "sampled" : s.Background).ToLowerInvariant();
            s.TextLight = s.GetColor("text_light", s.TextLight);
            s.TextDark = s.GetColor("text_dark", s.TextDark);
            s.UpColor = s.GetColor("color_up", s.UpColor);
            s.DownColor = s.GetColor("color_down", s.DownColor);
            s.BatteryChargeColor = s.GetColor("color_battery_charge", s.BatteryChargeColor);
            s.BatteryDischargeColor = s.GetColor("color_battery_discharge", s.BatteryDischargeColor);
            s.PowerColorMode = s.GetString("power_color", s.PowerColorMode).ToLowerInvariant();
            s.PowerLow = s.GetColor("power_low", s.PowerLow);
            s.PowerMid = s.GetColor("power_mid", s.PowerMid);
            s.PowerHigh = s.GetColor("power_high", s.PowerHigh);
            s.PowerMidW = s.GetInt("power_mid_w", s.PowerMidW);
            s.PowerHighW = s.GetInt("power_high_w", s.PowerHighW);
            return s;
        }

        public void Save()
        {
            try
            {
                string dir = System.IO.Path.GetDirectoryName(FilePath);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var sb = new StringBuilder();
                sb.AppendLine("# TaskbarMeter 配置；改完重启程序生效");
                sb.AppendLine("show_net=" + (ShowNet ? "1" : "0"));
                sb.AppendLine("show_power=" + (ShowPower ? "1" : "0"));
                sb.AppendLine("layout=" + Layout);
                sb.AppendLine("dock_mode=" + DockMode);
                sb.AppendLine("offset_px=" + OffsetPx.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("gap_px=" + GapPx.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("font_size_pt_x10=" + ((int)Math.Round(FontSizePt * 10)).ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("baseline_mw=" + BaselineMw.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("baseline_calibrated=" + (BaselineCalibrated ? "1" : "0"));
                sb.AppendLine("power_mode=" + PowerMode);
                sb.AppendLine("device_mode=" + DeviceMode);
                sb.AppendLine("background=" + Background);
                sb.AppendLine("sample_background=" + (Background == "sampled" ? "1" : "0"));
                sb.AppendLine("text_light=" + Hex(TextLight));
                sb.AppendLine("text_dark=" + Hex(TextDark));
                sb.AppendLine("color_up=" + Hex(UpColor));
                sb.AppendLine("color_down=" + Hex(DownColor));
                sb.AppendLine("color_battery_charge=" + Hex(BatteryChargeColor));
                sb.AppendLine("color_battery_discharge=" + Hex(BatteryDischargeColor));
                sb.AppendLine("power_color=" + PowerColorMode);
                sb.AppendLine("power_low=" + Hex(PowerLow));
                sb.AppendLine("power_mid=" + Hex(PowerMid));
                sb.AppendLine("power_high=" + Hex(PowerHigh));
                sb.AppendLine("power_mid_w=" + PowerMidW.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("power_high_w=" + PowerHighW.ToString(CultureInfo.InvariantCulture));
                File.WriteAllText(FilePath, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        private string GetString(string key, string fallback)
        {
            string v;
            return _values.TryGetValue(key, out v) && v.Length > 0 ? v : fallback;
        }

        private int GetInt(string key, int fallback)
        {
            string v;
            int r;
            if (_values.TryGetValue(key, out v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out r)) return r;
            return fallback;
        }

        private bool GetBool(string key, bool fallback)
        {
            string v;
            if (!_values.TryGetValue(key, out v)) return fallback;
            v = v.Trim().ToLowerInvariant();
            if (v == "1" || v == "true" || v == "yes" || v == "on") return true;
            if (v == "0" || v == "false" || v == "no" || v == "off") return false;
            return fallback;
        }

        private Color GetColor(string key, Color fallback)
        {
            string v;
            if (!_values.TryGetValue(key, out v)) return fallback;
            v = v.Trim().TrimStart('#');
            int rgb;
            if (v.Length == 6 && int.TryParse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rgb))
                return Color.FromArgb((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
            return fallback;
        }

        private static string Hex(Color c)
        {
            return "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");
        }
    }
}
