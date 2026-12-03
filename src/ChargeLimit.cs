using System;
using System.Management;

namespace TDPal
{
    // Battery charge limit (Acer's "battery health mode"): while it is on, the firmware stops charging at 80 %,
    // which slows battery wear. WMI root\WMI BatteryControl (needs administrator rights). The firmware keeps the
    // setting by itself, across restarts and without the app running, so it is read from the device, not stored.
    internal sealed class ChargeLimit
    {
        const byte Battery = 1, HealthMode = 1; // function bit 1 = health mode (bit 2 = calibration, not used)
        readonly object gate = new object();
        readonly ManagementObject obj;

        public ChargeLimit()
        {
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM BatteryControl"))
                {
                    foreach (ManagementObject o in s.Get()) { obj = o; break; }
                }
            }
            catch { obj = null; }
        }

        // The device's raw answer: the functions it offers (bit mask), a return code and one status byte per function.
        public bool ReadRaw(out byte functions, out byte[] ret, out byte[] status)
        {
            functions = 0; ret = null; status = null;
            if (obj == null) return false;
            try
            {
                lock (gate)
                {
                    ManagementBaseObject p = obj.GetMethodParameters("GetBatteryHealthControlStatus");
                    p["uBatteryNo"] = Battery;
                    p["uFunctionQuery"] = (byte)1;
                    p["uReserved"] = new byte[2];
                    ManagementBaseObject r = obj.InvokeMethod("GetBatteryHealthControlStatus", p, null);
                    functions = Convert.ToByte(r["uFunctionList"]);
                    ret = r["uReturn"] as byte[];
                    status = r["uFunctionStatus"] as byte[];
                    return true;
                }
            }
            catch { return false; }
        }

        // False if the device does not offer the limit. on: charging stops at 80 %.
        public bool Read(out bool on)
        {
            on = false;
            byte functions; byte[] ret, status;
            if (!ReadRaw(out functions, out ret, out status)) return false;
            if ((functions & HealthMode) == 0 || status == null || status.Length == 0) return false;
            on = status[0] != 0;
            return true;
        }

        // Returns the device's return code (0 = accepted), or -1 if the call failed.
        public int Set(bool on)
        {
            if (obj == null) return -1;
            try
            {
                lock (gate)
                {
                    ManagementBaseObject p = obj.GetMethodParameters("SetBatteryHealthControl");
                    p["uBatteryNo"] = Battery;
                    p["uFunctionMask"] = HealthMode;
                    p["uFunctionStatus"] = (byte)(on ? 1 : 0);
                    p["uReservedIn"] = new byte[5];
                    ManagementBaseObject r = obj.InvokeMethod("SetBatteryHealthControl", p, null);
                    return Convert.ToInt32(r["uReturn"]);
                }
            }
            catch { return -1; }
        }
    }
}
