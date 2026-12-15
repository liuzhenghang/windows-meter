using System;
using System.Net.NetworkInformation;

namespace TaskbarMeter
{
    /// <summary>
    /// 上下行速率：累计字节差 / 时间差。
    /// 用 NetworkInterface.GetIPStatistics()，同时覆盖 IPv4 + IPv6，无需管理员权限。
    ///
    /// 注意：GetAllNetworkInterfaces() 每次调用都要枚举网卡（实测约 9 ms），
    /// 1 Hz 采样下这是最大的一笔 CPU 开销，所以网卡列表 30 秒才刷新一次。
    /// </summary>
    internal sealed class NetworkMonitor
    {
        private long _lastIn = -1;
        private long _lastOut;
        private DateTime _lastAt;

        private NetworkInterface[] _adapters = new NetworkInterface[0];
        private DateTime _adaptersAt = DateTime.MinValue;
        private static readonly TimeSpan AdapterRefresh = TimeSpan.FromSeconds(30);

        public double DownBps { get; private set; }
        public double UpBps { get; private set; }

        public void Poll()
        {
            long totalIn, totalOut;
            if (!TryGetTotals(out totalIn, out totalOut)) return;

            DateTime now = DateTime.UtcNow;
            if (_lastIn >= 0)
            {
                double seconds = (now - _lastAt).TotalSeconds;
                if (seconds > 0.05)
                {
                    double down = (totalIn - _lastIn) / seconds;
                    double up = (totalOut - _lastOut) / seconds;
                    // 网卡重置/换网时计数器会回退，直接归零而不是显示负值
                    DownBps = down >= 0 ? down : 0;
                    UpBps = up >= 0 ? up : 0;
                }
            }
            _lastIn = totalIn;
            _lastOut = totalOut;
            _lastAt = now;
        }

        private bool TryGetTotals(out long totalIn, out long totalOut)
        {
            totalIn = 0;
            totalOut = 0;

            DateTime now = DateTime.UtcNow;
            if (_adapters.Length == 0 || now - _adaptersAt > AdapterRefresh)
            {
                try
                {
                    _adapters = NetworkInterface.GetAllNetworkInterfaces();
                }
                catch
                {
                    _adapters = new NetworkInterface[0];
                }
                _adaptersAt = now;
            }

            bool any = false;
            for (int i = 0; i < _adapters.Length; i++)
            {
                NetworkInterface ni = _adapters[i];
                try
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    NetworkInterfaceType type = ni.NetworkInterfaceType;
                    if (type == NetworkInterfaceType.Loopback) continue;
                    if (type == NetworkInterfaceType.Tunnel) continue;
                    if (ni.Speed <= 0) continue;

                    IPInterfaceStatistics st = ni.GetIPStatistics();
                    totalIn += st.BytesReceived;
                    totalOut += st.BytesSent;
                    any = true;
                }
                catch
                {
                    // 单个网卡读失败不影响整体
                }
            }
            return any;
        }
    }
}
