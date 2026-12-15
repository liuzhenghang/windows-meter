using System;
using System.Windows.Forms;

namespace TaskbarMeter
{
    internal static class Program
    {
        private const string MutexName = "Local\\TaskbarMeter.SingleInstance";

        [STAThread]
        private static int Main(string[] args)
        {
            EnableDpiAwareness();

            string shotPath = null;
            bool trayCrop = false;
            bool dump = false;
            bool foreground = false;
            bool restart = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "--shot" && i + 1 < args.Length) shotPath = args[++i];
                else if (a == "--tray") trayCrop = true;
                else if (a == "--dump") dump = true;
                else if (a == "--foreground") foreground = true;
                else if (a == "--restart") restart = true;
                else if (a == "--no-log") Log.Enabled = false;
            }

            if (shotPath != null) return Diagnostics.Shot(shotPath, trayCrop);

            if (dump || foreground)
            {
                Diagnostics.AttachParentConsole();
                return foreground ? Diagnostics.Foreground() : Diagnostics.Dump();
            }

            Log.Truncate();
            Log.Write("start, args=" + string.Join(" ", args));

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // 常驻小组件绝不弹“未处理的异常”对话框：全部进日志
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate (object s, System.Threading.ThreadExceptionEventArgs e)
            {
                Log.Error("ThreadException", e.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate (object s, UnhandledExceptionEventArgs e)
            {
                Log.Error("AppDomain", e.ExceptionObject as Exception);
            };

            bool createdNew;
            using (System.Threading.Mutex mutex = new System.Threading.Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    // 正常双击第二份就安静退出；只有 explorer 重启后的自我接管才等前一个让位
                    Log.Write("another instance is running, exit");
                    if (!restart) return 0;
                    if (!mutex.WaitOne(TimeSpan.FromSeconds(6))) return 0;
                }

                Settings settings = Settings.Load();
                Log.Write("settings: layout=" + settings.Layout + " show_net=" + settings.ShowNet +
                          " show_power=" + settings.ShowPower + " font=" + settings.FontSizePt + "pt");

                using (Sampler sampler = new Sampler(settings))
                using (MeterWindow form = new MeterWindow(settings, sampler))
                {
                    sampler.Updated += form.OnSample;
                    form.Shown += delegate
                    {
                        try { form.DockToTaskbar(); }
                        catch (Exception ex) { Log.Error("DockToTaskbar", ex); }
                        try { form.StartTimers(); }
                        catch (Exception ex) { Log.Error("StartTimers", ex); }
                        try { sampler.Start(); }
                        catch (Exception ex) { Log.Error("sampler.Start", ex); }
                    };
                    Application.Run(form);
                }
                Log.Write("exit");
                return 0;
            }
        }

        /// <summary>每显示器 DPI 感知 v2：坐标才是物理像素，贴条在 125%/175% 缩放下不会糊。</summary>
        private static void EnableDpiAwareness()
        {
            try
            {
                if (Native.SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
            }
            catch { }
            try
            {
                Native.SetProcessDpiAwareness(2);
                return;
            }
            catch { }
            try { Native.SetProcessDPIAware(); }
            catch { }
        }
    }
}
