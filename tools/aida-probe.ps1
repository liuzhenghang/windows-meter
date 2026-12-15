# AIDA64 shared memory probe (ASCII only: Windows PowerShell 5.1 reads .ps1 as ANSI)
# Usage:  pwsh -ExecutionPolicy Bypass -File aida-probe.ps1
# After AIDA64: File -> Preferences -> External Applications -> enable shared memory,
# this dumps the raw block so we can confirm the field layout.

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public class AidaProbe
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr OpenFileMapping(uint access, bool inherit, string name);
    [DllImport("kernel32.dll")]
    static extern IntPtr MapViewOfFile(IntPtr h, uint access, uint hi, uint lo, UIntPtr bytes);
    [DllImport("kernel32.dll")]
    static extern bool UnmapViewOfFile(IntPtr p);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")]
    static extern uint GetLastError();

    public static string[] Candidates = new string[] {
        "AIDA64_SensorValues", "Global\\AIDA64_SensorValues",
        "AIDA64SensorValues", "AIDA64_SharedMemory", "Global\\AIDA64_SharedMemory"
    };

    public static string Dump(int maxBytes)
    {
        IntPtr h = IntPtr.Zero;
        string used = null;
        foreach (string n in Candidates)
        {
            h = OpenFileMapping(0x0004, false, n);
            if (h != IntPtr.Zero) { used = n; break; }
        }
        if (h == IntPtr.Zero)
            return "shared memory NOT FOUND (err=" + GetLastError() + "). Enable it in AIDA64 first.";

        IntPtr p = MapViewOfFile(h, 0x0004, 0, 0, UIntPtr.Zero);
        if (p == IntPtr.Zero) { CloseHandle(h); return "MapViewOfFile failed err=" + GetLastError(); }

        try
        {
            byte[] buf = new byte[maxBytes];
            Marshal.Copy(p, buf, 0, maxBytes);

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("mapping name: " + used);
            sb.AppendLine("first 16 bytes as DWORD: " +
                BitConverter.ToUInt32(buf, 0) + ", " + BitConverter.ToUInt32(buf, 4) + ", " +
                BitConverter.ToUInt32(buf, 8) + ", " + BitConverter.ToUInt32(buf, 12));
            sb.AppendLine("--- printable ASCII runs (label = offset) ---");

            StringBuilder cur = new StringBuilder();
            int start = -1;
            for (int i = 0; i < buf.Length; i++)
            {
                byte b = buf[i];
                if (b >= 32 && b < 127)
                {
                    if (cur.Length == 0) start = i;
                    cur.Append((char)b);
                }
                else
                {
                    if (cur.Length >= 3) sb.AppendLine("  @" + start + "  " + cur);
                    cur.Length = 0;
                }
            }
            if (cur.Length >= 3) sb.AppendLine("  @" + start + "  " + cur);
            return sb.ToString();
        }
        finally
        {
            UnmapViewOfFile(p);
            CloseHandle(h);
        }
    }
}
'@

Write-Output ([AidaProbe]::Dump(4096))
