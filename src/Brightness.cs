using System;
using System.Management;

namespace TDPal
{
    // The built-in screen's brightness, through WMI (root\wmi WmiMonitorBrightness): the same setting as Windows'
    // brightness slider, kept by Windows. A call takes tens of milliseconds, so AppCore runs them off the UI thread.
    internal static class Brightness
    {
        static ManagementObject methods;
        static readonly object gate = new object();

        // 0-100, or -1 if the screen's brightness cannot be read.
        public static int Read()
        {
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\wmi", "SELECT CurrentBrightness FROM WmiMonitorBrightness WHERE Active = TRUE"))
                    foreach (ManagementObject o in s.Get())
                        using (o) return Convert.ToInt32(o["CurrentBrightness"]);
            }
            catch { }
            return -1;
        }

        public static bool Set(int pct)
        {
            pct = Math.Max(0, Math.Min(100, pct));
            lock (gate)
            {
                try
                {
                    if (methods == null)
                        using (var s = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightnessMethods WHERE Active = TRUE"))
                            foreach (ManagementObject o in s.Get()) { methods = o; break; }
                    if (methods == null) return false;
                    methods.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)pct });
                    return true;
                }
                catch { methods = null; return false; } // e.g. the screen was reset: look it up again next time
            }
        }
    }
}
