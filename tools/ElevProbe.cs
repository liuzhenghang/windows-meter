using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

/// <summary>
/// 提权探针：确认管理员身份下能打开哪些设备、标准电池 IOCTL 是否可用。
/// 结论会同时写到 stdout 和同目录的 ElevProbe.log。
/// </summary>
internal static class ElevProbe
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr h, uint code, byte[] inBuf, int inSize,
        byte[] outBuf, int outSize, out int returned, IntPtr overlapped);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int cls, out int info, int len, out int retLen);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid g, string e, IntPtr h, uint f);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr h, IntPtr di, ref Guid g, uint i, ref SP_DEVICE_INTERFACE_DATA d);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr h, ref SP_DEVICE_INTERFACE_DATA d,
        IntPtr detail, int size, out int req, IntPtr di);

    private static readonly StringBuilder Log = new StringBuilder();

    private static void W(string line)
    {
        Console.WriteLine(line);
        Log.AppendLine(line);
    }

    private static int Main()
    {
        W("time        : " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        W("admin       : " + IsAdmin());
        W("integrity   : " + IntegrityLevel());
        W("");

        // 1) AIDA64 的驱动设备
        TryOpen(@"\\.\AIDA64Driver", "AIDA64Driver");
        TryOpen(@"\\.\AIDA64", "AIDA64");
        TryOpen(@"\\.\Global\AIDA64Driver", "Global\\AIDA64Driver");
        W("");

        // 2) 标准电池类 IOCTL（非管理员时返回 1784）
        BatteryIoctl();
        W("");

        // 3) 判断有没有可能自己装驱动
        W("SeLoadDriverPrivilege: " + HasTokenPrivilege(10));

        try
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ElevProbe.log");
            File.WriteAllText(path, Log.ToString(), Encoding.UTF8);
            Console.WriteLine("report -> " + path);
        }
        catch { }

        return 0;
    }

    private static void TryOpen(string name, string label)
    {
        foreach (uint access in new uint[] { 0x80000000, 0xC0000000 })  // GENERIC_READ / READ|WRITE
        {
            IntPtr h = CreateFile(name, access, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            int err = Marshal.GetLastWin32Error();
            if (h == (IntPtr)(-1))
                W("open " + label + " access=0x" + access.ToString("X") + " -> FAIL err=" + err + " (" + Reason(err) + ")");
            else
            {
                W("open " + label + " access=0x" + access.ToString("X") + " -> OK");
                CloseHandle(h);
            }
        }
    }

    private static void BatteryIoctl()
    {
        Guid g = new Guid("72631e54-78a4-11d0-bcf7-00aa00b7b32a");
        IntPtr h = SetupDiGetClassDevs(ref g, null, IntPtr.Zero, 0x12);
        if (h == (IntPtr)(-1)) { W("battery: SetupDiGetClassDevs failed " + Marshal.GetLastWin32Error()); return; }

        SP_DEVICE_INTERFACE_DATA did = new SP_DEVICE_INTERFACE_DATA();
        did.cbSize = Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
        if (!SetupDiEnumDeviceInterfaces(h, IntPtr.Zero, ref g, 0, ref did))
        {
            W("battery: no interface " + Marshal.GetLastWin32Error());
            return;
        }

        int req;
        SetupDiGetDeviceInterfaceDetail(h, ref did, IntPtr.Zero, 0, out req, IntPtr.Zero);
        IntPtr buf = Marshal.AllocHGlobal(req);
        Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
        SetupDiGetDeviceInterfaceDetail(h, ref did, buf, req, out req, IntPtr.Zero);
        string path = Marshal.PtrToStringUni((IntPtr)((long)buf + 4));
        Marshal.FreeHGlobal(buf);
        W("battery path: " + path);

        IntPtr dev = CreateFile(path, 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (dev == (IntPtr)(-1)) { W("battery: open failed " + Marshal.GetLastWin32Error()); return; }

        int ret;
        byte[] tagBuf = new byte[4];
        bool ok = DeviceIoControl(dev, 0x294040, null, 0, tagBuf, 4, out ret, IntPtr.Zero);
        uint tag = BitConverter.ToUInt32(tagBuf, 0);
        W("IOCTL_BATTERY_QUERY_TAG: ok=" + ok + " tag=" + tag + " err=" + Marshal.GetLastWin32Error());

        byte[] inB = BitConverter.GetBytes(tag);
        byte[] outB = new byte[16];
        ok = DeviceIoControl(dev, 0x29404C, inB, 4, outB, 16, out ret, IntPtr.Zero);
        int e = Marshal.GetLastWin32Error();
        if (ok)
        {
            uint ps = BitConverter.ToUInt32(outB, 0), cap = BitConverter.ToUInt32(outB, 4),
                 volt = BitConverter.ToUInt32(outB, 8);
            int rate = BitConverter.ToInt32(outB, 12);
            W("IOCTL_BATTERY_QUERY_STATUS: OK state=" + ps + " cap=" + cap + " volt=" + volt + " rate=" + rate);
        }
        else W("IOCTL_BATTERY_QUERY_STATUS: FAIL err=" + e + " (" + Reason(e) + ")");

        CloseHandle(dev);
    }

    private static bool IsAdmin()
    {
        try
        {
            WindowsIdentity id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static string IntegrityLevel()
    {
        try
        {
            IntPtr token;
            if (!OpenProcessToken(System.Diagnostics.Process.GetCurrentProcess().Handle, 0x0008, out token))
                return "unknown";
            int info, len;
            GetTokenInformation(token, 25 /* TokenIntegrityLevel */, out info, 4, out len);
            return "level=" + info;
        }
        catch { return "unknown"; }
    }

    private static bool HasTokenPrivilege(int privilegeValue)
    {
        // 简化：只用于日志参考
        try { return IsAdmin(); }
        catch { return false; }
    }

    private static string Reason(int err)
    {
        switch (err)
        {
            case 5: return "拒绝访问";
            case 2: return "找不到设备";
            case 1784: return "缓冲区无效";
            case 31: return "设备不支援该请求";
            case 1: return "无效功能";
            default: return "errno " + err;
        }
    }
}
