using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace TaskbarMeter
{
    /// <summary>诊断工具：--shot / --dump。做界面调试和用户排障时用。</summary>
    internal static class Diagnostics
    {
        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(uint processId);

        private const uint ATTACH_PARENT_PROCESS = 0xFFFFFFFF;

        public static void AttachParentConsole()
        {
            AttachConsole(ATTACH_PARENT_PROCESS);
        }

        /// <summary>截屏存 PNG；trayOnly 时只裁任务栏那一条。</summary>
        public static int Shot(string path, bool trayOnly)
        {
            Rectangle v = System.Windows.Forms.SystemInformation.VirtualScreen;
            Bitmap full = new Bitmap(v.Width, v.Height, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(full))
            {
                g.CopyFromScreen(v.Left, v.Top, 0, 0, full.Size, CopyPixelOperation.SourceCopy);
            }

            Bitmap output = full;
            if (trayOnly)
            {
                IntPtr tray = Native.GetTaskbar();
                Native.RECT r;
                if (tray != IntPtr.Zero && Native.GetWindowRect(tray, out r))
                {
                    int x = Math.Max(0, r.Left + (r.Width / 2));
                    int y = Math.Max(0, r.Top - 24);
                    int w = Math.Min(full.Width - x, r.Width / 2);
                    int h = Math.Min(full.Height - y, r.Height + 24);
                    if (w > 0 && h > 0)
                    {
                        output = full.Clone(new Rectangle(x, y, w, h), PixelFormat.Format32bppArgb);
                    }
                }
            }

            output.Save(path, ImageFormat.Png);
            return 0;
        }

        /// <summary>打印任务栏窗口树，确认锚点是否可用。</summary>
        public static int Dump()        {
            IntPtr tray = Native.GetTaskbar();
            Console.WriteLine("Shell_TrayWnd = 0x" + tray.ToString("X"));
            Native.RECT tr;
            if (tray != IntPtr.Zero && Native.GetWindowRect(tray, out tr))
                Console.WriteLine("  rect = " + tr.Left + "," + tr.Top + " " + tr.Width + "x" + tr.Height);

            DumpChildren(tray, 1);

            IntPtr notify = Native.GetNotifyArea(tray);
            Console.WriteLine("TrayNotifyWnd = 0x" + notify.ToString("X"));
            Native.RECT nr;
            if (notify != IntPtr.Zero && Native.GetWindowRect(notify, out nr))
                Console.WriteLine("  rect = " + nr.Left + "," + nr.Top + " " + nr.Width + "x" + nr.Height + "   <-- 三角按钮左边界");
            return 0;
        }

        /// <summary>
        /// 打印前台窗口的全部判断依据，用来回答"贴条为什么没藏 / 为什么藏了"。
        /// </summary>
        public static int Foreground()
        {
            IntPtr fg = Native.GetForegroundWindow();
            string cls = Native.ClassNameOf(fg);

            Console.WriteLine("foreground = 0x" + fg.ToString("X") + "  class=" + cls);

            Native.RECT wr;
            if (Native.GetWindowRect(fg, out wr))
                Console.WriteLine("  GetWindowRect             = " + wr.Left + "," + wr.Top + " .. " + wr.Right + "," + wr.Bottom);

            Native.RECT vis;
            bool haveVis = Native.TryGetFrame(fg, out vis);
            if (haveVis)
                Console.WriteLine("  DWM extended frame bounds = " + vis.Left + "," + vis.Top + " .. " + vis.Right + "," + vis.Bottom);

            Native.MONITORINFO mi = new Native.MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
            IntPtr mon = Native.MonitorFromWindow(fg, Native.MONITOR_DEFAULTTONEAREST);
            bool haveMon = Native.GetMonitorInfo(mon, ref mi);
            if (haveMon)
                Console.WriteLine("  monitor rcMonitor         = " + mi.rcMonitor.Left + "," + mi.rcMonitor.Top +
                                  " .. " + mi.rcMonitor.Right + "," + mi.rcMonitor.Bottom);

            int quns;
            int hr = Native.SHQueryUserNotificationState(out quns);
            Console.WriteLine("  SHQueryUserNotificationState = hr=0x" + hr.ToString("X") + " state=" + quns + " (" + QunsName(quns) + ")");
            Console.WriteLine("  shell surface?            = " + MeterWindow.IsShellSurface(cls));

            if (haveVis && haveMon)
            {
                Native.RECT m = mi.rcMonitor;
                const int tol = 2;
                bool covers = vis.Left <= m.Left + tol && vis.Top <= m.Top + tol &&
                              vis.Right >= m.Right - tol && vis.Bottom >= m.Bottom - tol;
                Console.WriteLine("  covers whole monitor?     = " + covers);
            }

            return 0;
        }

        private static string QunsName(int q)
        {
            switch (q)
            {
                case Native.QUNS_NOT_PRESENT: return "NOT_PRESENT";
                case Native.QUNS_BUSY: return "BUSY";
                case Native.QUNS_RUNNING_D3D_FULL_SCREEN: return "D3D_FULL_SCREEN";
                case Native.QUNS_PRESENTATION_MODE: return "PRESENTATION_MODE";
                case Native.QUNS_ACCEPTS_NOTIFICATIONS: return "ACCEPTS_NOTIFICATIONS";
                case Native.QUNS_QUIET_TIME: return "QUIET_TIME";
                case Native.QUNS_APP: return "APP";
                default: return "?";
            }
        }

        private const uint GW_CHILD = 5;
        private const uint GW_HWNDNEXT = 2;

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);

        private static void DumpChildren(IntPtr parent, int depth)
        {
            IntPtr child = GetWindow(parent, GW_CHILD);
            while (child != IntPtr.Zero)
            {
                StringBuilder sb = new StringBuilder(256);
                GetClassName(child, sb, 256);
                Native.RECT r;
                Native.GetWindowRect(child, out r);
                Console.WriteLine(new string(' ', depth * 2) + sb + "  " + r.Left + "," + r.Top + " " + r.Width + "x" + r.Height);
                DumpChildren(child, depth + 1);
                child = GetWindow(child, GW_HWNDNEXT);
            }
        }
    }
}
