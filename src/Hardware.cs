using System;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace TDPal
{
    // Acer EC over HID-over-I2C: ACPI\1025174B Col01, feature report 0xA0.
    internal sealed class EcHid : IDisposable
    {
        readonly object gate = new object();
        readonly SafeFileHandle handle;

        public EcHid()
        {
            string path = Native.FindHid("1025174b", "col01");
            if (path != null)
                handle = Native.CreateFile(path, Native.GENERIC_READ | Native.GENERIC_WRITE, Native.FILE_SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
        }

        public bool IsOpen { get { return handle != null && !handle.IsInvalid; } }

        // Sends a 64-byte request and returns the 64-byte reply, or null. Acer's own service shares the
        // device, so a reply is only accepted if it answers the same command group.
        byte[] Query(byte[] payload)
        {
            if (!IsOpen) return null;
            lock (gate)
            {
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    var outBuf = new byte[65];
                    outBuf[0] = 0xA0;
                    Array.Copy(payload, 0, outBuf, 1, Math.Min(64, payload.Length));
                    if (!Native.HidD_SetFeature(handle, outBuf, 65)) { Thread.Sleep(50); continue; }
                    Thread.Sleep(35);
                    var inBuf = new byte[65];
                    inBuf[0] = 0xA0;
                    if (!Native.HidD_GetFeature(handle, inBuf, 65)) { Thread.Sleep(50); continue; }
                    if (inBuf[1] == 0x00 && inBuf[2] == 0xE0 && inBuf[3] == payload[2])
                    {
                        var reply = new byte[64];
                        Array.Copy(inBuf, 1, reply, 0, 64);
                        return reply;
                    }
                    Thread.Sleep(80);
                }
                return null;
            }
        }

        static byte[] Req(params byte[] head)
        {
            var p = new byte[64];
            Array.Copy(head, p, head.Length);
            return p;
        }

        static int Word(byte[] b, int i) { return b[i] | (b[i + 1] << 8); }

        // Operating mode: 0 Balanced, 1 Turbo, 2 Quiet, 3 Manual.
        public int GetMode()
        {
            byte[] r = Query(Req(0x00, 0xA0, 0x01, 0x00, 0x02));
            return r == null ? -1 : r[4];
        }

        // Returns {PL1, X, PL2} in watts for a mode, or null.
        public int[] GetLimits(byte mode)
        {
            byte[] r = Query(Req(0x00, 0xA0, 0x02, 0x00, 0x02, mode));
            if (r == null || r[5] != mode) return null;
            return new[] { Word(r, 6), Word(r, 8), Word(r, 10) };
        }

        // Limit range: idx 1 = PL1 min, 2 = PL1 max, 4 = PL2 max. Returns -1 on failure.
        public int GetRange(byte idx)
        {
            byte[] p = Req(0x00, 0xA0, 0x02, 0x00, 0x03, 0x03);
            p[25] = idx;
            byte[] r = Query(p);
            if (r == null || r[25] != idx) return -1;
            return Word(r, 26);
        }

        public bool SetLimits(byte mode, int pl1, int x, int pl2)
        {
            byte[] p = Req(0x00, 0xA0, 0x02, 0x00, 0x01, mode,
                (byte)pl1, (byte)(pl1 >> 8), (byte)x, (byte)(x >> 8), (byte)pl2, (byte)(pl2 >> 8));
            for (int k = 12; k < 25; k++) p[k] = 0xFF; // padding exactly as PredatorSense sends it
            return Query(p) != null;
        }

        public bool SetMode(byte mode) { return Query(Req(0x00, 0xA0, 0x01, 0x00, 0x01, mode)) != null; }

        public void Dispose() { if (handle != null) handle.Dispose(); }
    }

    // Fans via WMI root\WMI AcerGamingFunction (needs administrator rights).
    internal sealed class Fans
    {
        public const int Auto = 1, Max = 2, Custom = 3;
        public const int Fan1 = 2, Fan2 = 3; // speed indices
        readonly ManagementObject obj;

        public Fans()
        {
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM AcerGamingFunction"))
                {
                    foreach (ManagementObject o in s.Get()) { obj = o; break; }
                }
            }
            catch { obj = null; }
        }

        public bool Available { get { return obj != null; } }

        readonly object callGate = new object();

        ulong Call(string method, object arg)
        {
            lock (callGate) // called from the UI thread (sensors) and the apply thread (settings)
            {
                ManagementBaseObject inParams = obj.GetMethodParameters(method);
                inParams["gmInput"] = arg;
                ManagementBaseObject outParams = obj.InvokeMethod(method, inParams, null);
                return Convert.ToUInt64(outParams["gmOutput"]);
            }
        }

        // Sets both fans to the same mode (bitmask 0x6 = fan 1 | fan 2).
        public bool SetMode(int mode)
        {
            ulong v = 0x6UL | ((ulong)mode << 18) | ((ulong)mode << 20);
            return (Call("SetGamingFanBehavior", v) & 0xFF) == 0;
        }

        // GetGamingSysInfo sensors (input = sensor << 8 | 1): 0x01 CPU temperature (°C, responds to load),
        // 0x04 fan 1 RPM, 0x08 fan 2 RPM. Returns -1 if unavailable.
        public int ReadSensor(int sensor)
        {
            if (obj == null) return -1;
            try
            {
                ulong r = Call("GetGamingSysInfo", (uint)((sensor << 8) | 1));
                return (r & 0xFF) == 0 ? (int)((r >> 8) & 0xFFFF) : -1;
            }
            catch { return -1; }
        }

        public bool SetSpeed(int fanIndex, int percent)
        {
            percent = Math.Max(0, Math.Min(100, percent));
            ulong v = (ulong)(uint)fanIndex | ((ulong)(uint)percent << 8);
            return (Call("SetGamingFanSpeed", v) & 0xFF) == 0;
        }
    }

    // Read-only telemetry: CPU package power (RAPL) and the ACPI thermal zone.
    internal sealed class Sensors
    {
        readonly PerformanceCounter package;

        public Sensors()
        {
            try
            {
                package = new PerformanceCounter("Energy Meter", "Power", "RAPL_Package0_PKG", true);
                package.NextValue();
            }
            catch { package = null; }
        }

        public double PackageWatts()
        {
            try
            {
                if (package == null) return double.NaN;
                lock (package) return package.NextValue() / 1000.0; // read on a worker thread, restarted from the UI thread
            }
            catch { return double.NaN; }
        }

        // Whole-device power comes from the battery: on battery, DischargeRate (mW) is everything the device draws.
        // Returns false if no battery data is available.
        public bool ReadBattery(out bool onAc, out int dischargeMw, out int chargeMw, out int remainingMwh, out int fullMwh)
        {
            onAc = false; dischargeMw = 0; chargeMw = 0; remainingMwh = 0; fullMwh = 0;
            try
            {
                bool found = false;
                using (var s = new ManagementObjectSearcher(@"root\WMI", "SELECT PowerOnline, DischargeRate, ChargeRate, RemainingCapacity FROM BatteryStatus"))
                {
                    foreach (ManagementObject o in s.Get())
                    {
                        onAc = Convert.ToBoolean(o["PowerOnline"]);
                        dischargeMw += Convert.ToInt32(o["DischargeRate"]);
                        chargeMw += Convert.ToInt32(o["ChargeRate"]);
                        remainingMwh += Convert.ToInt32(o["RemainingCapacity"]);
                        found = true;
                    }
                }
                if (!found) return false;
                if (fullCapacityMwh <= 0 || DateTime.UtcNow > fullCapacityReadAt.AddMinutes(5))
                {
                    int full = 0;
                    using (var s = new ManagementObjectSearcher(@"root\WMI", "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity"))
                        foreach (ManagementObject o in s.Get()) full += Convert.ToInt32(o["FullChargedCapacity"]);
                    fullCapacityMwh = full;
                    fullCapacityReadAt = DateTime.UtcNow;
                }
                fullMwh = fullCapacityMwh;
                return true;
            }
            catch { return false; }
        }

        int fullCapacityMwh;
        DateTime fullCapacityReadAt;

        public double TemperatureC()
        {
            try
            {
                double max = double.NaN;
                using (var s = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"))
                {
                    foreach (ManagementObject o in s.Get())
                    {
                        double c = Convert.ToDouble(o["CurrentTemperature"]) / 10.0 - 273.15;
                        if (c > 0 && c < 130 && (double.IsNaN(max) || c > max)) max = c;
                    }
                }
                return max;
            }
            catch { return double.NaN; }
        }
    }

    // Predator button: built-in controller 0502:F901 MI_02 Col04 sends 37 81 FF on press.
    // The controller can re-enumerate during Modern Standby, which invalidates the open handle, so the
    // listener reopens the device whenever a read fails (checked every 2 s until it is back).
    internal sealed class ButtonWatcher : IDisposable
    {
        public event EventHandler PredatorPressed;
        readonly object gate = new object();
        FileStream stream;
        volatile bool stopping;

        public bool Started { get; private set; }

        public void Start()
        {
            Started = TryOpen();
            var t = new Thread(Loop);
            t.IsBackground = true;
            t.Name = "PredatorButton";
            t.Start();
        }

        bool TryOpen()
        {
            string path = Native.FindHid("vid_0502&pid_f901&mi_02", "col04");
            if (path == null) return false;
            SafeFileHandle h = Native.CreateFile(path, Native.GENERIC_READ, Native.FILE_SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) return false;
            lock (gate)
            {
                if (stopping) { h.Dispose(); return false; }
                stream = new FileStream(h, FileAccess.Read, 3, false);
            }
            return true;
        }

        void CloseStream()
        {
            lock (gate) { try { if (stream != null) stream.Dispose(); } catch { } stream = null; }
        }

        void Loop()
        {
            var b = new byte[3];
            int lastPress = Environment.TickCount - 1000;
            while (!stopping)
            {
                FileStream s;
                lock (gate) s = stream;
                if (s == null)
                {
                    Thread.Sleep(2000);
                    if (!stopping && TryOpen()) Started = true;
                    continue;
                }
                int n;
                try { n = s.Read(b, 0, 3); }
                catch { n = -1; }
                if (n <= 0) { CloseStream(); Thread.Sleep(500); continue; } // device gone (e.g. after standby): reopen
                if (n >= 2 && b[0] == 0x37 && b[1] == 0x81)
                {
                    // A second report this soon after the first is not a second press: it would close the panel
                    // that just opened. Logged, to see whether the button really does this.
                    int now = Environment.TickCount, gap = now - lastPress;
                    lastPress = now;
                    if (gap >= 0 && gap < 250) { AppLog.Write("Predator button: ignored a second report after " + gap + " ms"); continue; }
                    EventHandler handler = PredatorPressed;
                    try { if (handler != null) handler(this, EventArgs.Empty); }
                    catch { } // a failing handler must not stop the listener
                }
            }
        }

        public void Dispose()
        {
            stopping = true;
            CloseStream();
        }
    }
}
