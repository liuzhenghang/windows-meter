using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace TaskbarMeter
{
    /// <summary>
    /// 逐进程网速。Windows 11 24H2（26100）起内核给每个进程维护了
    /// BytesIn / BytesOut 累计计数（PROCESS_NETWORK_COUNTERS），查询只需要
    /// PROCESS_QUERY_LIMITED_INFORMATION 权限，不需要管理员、不需要 ETW 会话。
    /// 更老的 Windows 上该查询返回 STATUS_INVALID_INFO_CLASS，Supported=false，
    /// 面板会给出说明而不是编造数据。
    ///
    /// 只在网络悬浮面板打开时采样（1 Hz），关闭即停，平时零开销。
    /// </summary>
    internal sealed class ProcessNetworkMonitor : IDisposable
    {
        public sealed class Entry
        {
            public string Name;
            public string Path;
            public double UpBps;
            public double DownBps;
        }

        private sealed class Counter
        {
            public long Creation;
            public ulong In;
            public ulong Out;
        }

        private sealed class Aggregate
        {
            public string Name;
            public string Path;
            public double Up;
            public double Down;
        }

        private const int MaxEntries = 10;

        private readonly object _pollLock = new object();
        private readonly Dictionary<int, Counter> _previous = new Dictionary<int, Counter>();
        private System.Threading.Timer _timer;
        private Stopwatch _clock = new Stopwatch();
        private double _lastSeconds;
        private bool _disposed;

        private volatile List<Entry> _topUp = new List<Entry>();
        private volatile List<Entry> _topDown = new List<Entry>();
        private volatile bool _ready;

        public event EventHandler Updated;

        public bool Supported { get; private set; }
        public bool Ready { get { return _ready; } }
        public List<Entry> TopUp { get { return _topUp; } }
        public List<Entry> TopDown { get { return _topDown; } }

        public ProcessNetworkMonitor()
        {
            Supported = ProbeSupported();
        }

        private static bool ProbeSupported()
        {
            try
            {
                int pid;
                using (Process self = Process.GetCurrentProcess()) pid = self.Id;
                IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (h == IntPtr.Zero) return true;   // 连自己都打不开：不妄下结论，采样时再判断
                try
                {
                    Native.PROCESS_NETWORK_COUNTERS info;
                    int ret;
                    int st = Native.NtQueryInformationProcess(h, Native.ProcessNetworkIoCounters,
                        out info, Marshal.SizeOf(typeof(Native.PROCESS_NETWORK_COUNTERS)), out ret);
                    if (st == 0) return true;
                    Log.Write("process network counters unsupported: status=0x" + st.ToString("X8"));
                    return false;
                }
                finally
                {
                    Native.CloseHandle(h);
                }
            }
            catch
            {
                return false;
            }
        }

        public void Start()
        {
            if (_disposed || !Supported) return;
            lock (_pollLock)
            {
                if (_timer != null) return;
                _previous.Clear();
                _topUp = new List<Entry>();
                _topDown = new List<Entry>();
                _ready = false;
                _clock = Stopwatch.StartNew();
                _lastSeconds = -1;
                _timer = new System.Threading.Timer(Poll, null, 0, 1000);
            }
        }

        public void Stop()
        {
            lock (_pollLock)
            {
                if (_timer != null)
                {
                    _timer.Dispose();
                    _timer = null;
                }
                _previous.Clear();
                _topUp = new List<Entry>();
                _topDown = new List<Entry>();
                _ready = false;
            }
        }

        private void Poll(object state)
        {
            try
            {
                lock (_pollLock)
                {
                    if (_timer == null || _disposed) return;
                    PollCore();
                }
            }
            catch (Exception ex)
            {
                Log.Error("ProcessNetworkMonitor.Poll", ex);
            }
            EventHandler handler = Updated;
            if (handler != null)
            {
                try { handler(this, EventArgs.Empty); }
                catch { }
            }
        }

        private void PollCore()
        {
            double seconds = _clock.Elapsed.TotalSeconds;
            double dt = _lastSeconds < 0 ? 0 : seconds - _lastSeconds;
            _lastSeconds = seconds;
            if (dt < 0.05) dt = 0;

            Dictionary<int, Counter> current = new Dictionary<int, Counter>();
            Dictionary<string, Aggregate> totals =
                new Dictionary<string, Aggregate>(StringComparer.OrdinalIgnoreCase);

            Process[] processes;
            try { processes = Process.GetProcesses(); }
            catch { processes = new Process[0]; }

            for (int i = 0; i < processes.Length; i++)
            {
                Process p = processes[i];
                int pid = 0;
                try { pid = p.Id; } catch { }
                try
                {
                    if (pid <= 4) continue;
                    IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                    if (h == IntPtr.Zero) continue;
                    try
                    {
                        Native.PROCESS_NETWORK_COUNTERS info;
                        int ret;
                        int st = Native.NtQueryInformationProcess(h, Native.ProcessNetworkIoCounters,
                            out info, Marshal.SizeOf(typeof(Native.PROCESS_NETWORK_COUNTERS)), out ret);
                        if (st != 0) continue;

                        long creation = 0, exit = 0, kernel = 0, user = 0;
                        Native.GetProcessTimes(h, out creation, out exit, out kernel, out user);

                        string path = QueryImagePath(h);
                        if (string.IsNullOrEmpty(path))
                        {
                            try { path = p.ProcessName + ".exe"; } catch { path = null; }
                        }
                        string name = FileNameOf(path);
                        if (string.IsNullOrEmpty(name)) name = path;
                        if (string.IsNullOrEmpty(name)) name = "PID " + pid;

                        Counter now = new Counter();
                        now.Creation = creation;
                        now.In = info.BytesIn;
                        now.Out = info.BytesOut;
                        current[pid] = now;

                        Counter prev;
                        double downRate = 0, upRate = 0;
                        if (dt > 0 && _previous.TryGetValue(pid, out prev) && prev.Creation == creation)
                        {
                            if (now.In >= prev.In) downRate = (now.In - prev.In) / dt;
                            if (now.Out >= prev.Out) upRate = (now.Out - prev.Out) / dt;
                        }

                        Aggregate agg;
                        if (!totals.TryGetValue(name, out agg))
                        {
                            agg = new Aggregate();
                            agg.Name = name;
                            agg.Path = path;
                            totals[name] = agg;
                        }
                        agg.Down += downRate;
                        agg.Up += upRate;
                        if (string.IsNullOrEmpty(agg.Path) && !string.IsNullOrEmpty(path)) agg.Path = path;
                    }
                    finally
                    {
                        Native.CloseHandle(h);
                    }
                }
                catch
                {
                    // 单个进程读不到（受保护/退出）不影响其它进程
                }
                finally
                {
                    try { p.Dispose(); } catch { }
                }
            }

            _previous.Clear();
            foreach (KeyValuePair<int, Counter> kv in current) _previous[kv.Key] = kv.Value;

            // 第一次采样只建立基线（dt==0），第二次起 dt>0 才有速率
            if (dt > 0)
            {
                _topUp = BuildTop(totals, true);
                _topDown = BuildTop(totals, false);
                _ready = true;
            }
        }

        private static List<Entry> BuildTop(Dictionary<string, Aggregate> totals, bool up)
        {
            List<Aggregate> list = new List<Aggregate>(totals.Values);
            if (up) list.Sort(delegate(Aggregate a, Aggregate b) { return b.Up.CompareTo(a.Up); });
            else list.Sort(delegate(Aggregate a, Aggregate b) { return b.Down.CompareTo(a.Down); });

            List<Entry> result = new List<Entry>();
            for (int i = 0; i < list.Count && result.Count < MaxEntries; i++)
            {
                Aggregate a = list[i];
                double rate = up ? a.Up : a.Down;
                if (rate <= 0) break;
                Entry e = new Entry();
                e.Name = a.Name;
                e.Path = a.Path;
                e.UpBps = a.Up;
                e.DownBps = a.Down;
                result.Add(e);
            }
            return result;
        }

        private static string QueryImagePath(IntPtr h)
        {
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (Native.QueryFullProcessImageName(h, 0, sb, ref size)) return sb.ToString();
            }
            catch { }
            return null;
        }

        private static string FileNameOf(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            int i = path.LastIndexOf('\\');
            return i >= 0 && i + 1 < path.Length ? path.Substring(i + 1) : path;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
        }
    }
}
