using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace TDPal
{
    // "CPU boost" off = the power plan's "maximum processor state" at 99 % for all three core classes, on AC and
    // on battery. At 99 % the CPU no longer uses its turbo frequencies. Measured in Quiet on the Atlas 8:
    // 14 busy cores 45 W -> 12.6 W; a light game 12 W -> 3 W at the same frame rate; a 3D game about 3 W less.
    // It does not limit the GPU. (The plan's "maximum processor frequency" would allow finer steps, but something
    // on the device rewrites that setting on AC within seconds.)
    //
    // The plan keeps the value after the app exits, so what each plan had before is recorded in settings.ini
    // ("cpu_max_<plan>_<n>", -1 = nothing to put back) and written back when boost is turned on again, on exit
    // and on uninstall.
    internal static class CpuBoost
    {
        const uint NoBoost = 99;
        const string KeyPrefix = "cpu_max_";
        static readonly Guid Processor = new Guid("54533251-82be-4824-96c1-47b60b740d00");
        static readonly Guid[] MaxState =
        {
            new Guid("bc5038f7-23e0-4960-96da-33abaf5935ec"),
            new Guid("bc5038f7-23e0-4960-96da-33abaf5935ed"), // efficiency class 1
            new Guid("bc5038f7-23e0-4960-96da-33abaf5935ee"), // efficiency class 2
        };
        static readonly object gate = new object();

        [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
        [DllImport("powrprof.dll")] static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);
        [DllImport("powrprof.dll")] static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
        [DllImport("powrprof.dll")] static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
        [DllImport("powrprof.dll")] static extern uint PowerWriteACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);
        [DllImport("powrprof.dll")] static extern uint PowerWriteDCValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr mem);

        static bool ActiveScheme(out Guid scheme)
        {
            scheme = Guid.Empty;
            IntPtr p;
            if (PowerGetActiveScheme(IntPtr.Zero, out p) != 0 || p == IntPtr.Zero) return false;
            try { scheme = (Guid)Marshal.PtrToStructure(p, typeof(Guid)); }
            finally { LocalFree(p); }
            return true;
        }

        // n: 0-2 = AC value of class 0-2, 3-5 = battery value of class 0-2.
        static bool Read(Guid scheme, int n, out uint value)
        {
            Guid sub = Processor, setting = MaxState[n % 3];
            return (n < 3 ? PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out value)
                          : PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out value)) == 0;
        }

        static bool Write(Guid scheme, int n, uint value)
        {
            Guid sub = Processor, setting = MaxState[n % 3];
            return (n < 3 ? PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, value)
                          : PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, value)) == 0;
        }

        static string Key(Guid scheme, int n) { return KeyPrefix + scheme.ToString("D") + "_" + n; }

        // True when the active plan already has boost off (nothing to write).
        public static bool IsOff()
        {
            lock (gate)
            {
                Guid scheme;
                if (!ActiveScheme(out scheme)) return true; // cannot tell: do not keep re-applying
                for (int n = 0; n < 6; n++)
                {
                    uint v;
                    if (Read(scheme, n, out v) && v != NoBoost) return false;
                }
                return true;
            }
        }

        // Turns boost off in the active plan. Returns false if the plan could not be written.
        public static bool TurnOff()
        {
            lock (gate)
            {
                Guid scheme;
                if (!ActiveScheme(out scheme)) return false;
                bool ok = true, changed = false;
                for (int n = 0; n < 6; n++)
                {
                    uint v;
                    if (!Read(scheme, n, out v) || v == NoBoost) continue; // setting not present, or already off
                    if (Settings.ReadInt(Key(scheme, n), -1) < 0) Settings.WriteInt(Key(scheme, n), (int)v);
                    if (Write(scheme, n, NoBoost)) changed = true;
                    else if (n % 3 == 0) ok = false; // the classes above 0 are optional
                }
                if (changed && PowerSetActiveScheme(IntPtr.Zero, ref scheme) != 0) ok = false;
                return ok;
            }
        }

        // Puts back what every plan had before TurnOff changed it. Does nothing if nothing was recorded.
        public static bool Restore()
        {
            lock (gate)
            {
                bool ok = true, changed = false;
                foreach (KeyValuePair<string, int> kv in Settings.ReadAll())
                {
                    if (!kv.Key.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase) || kv.Value < 0) continue;
                    string rest = kv.Key.Substring(KeyPrefix.Length);
                    int cut = rest.LastIndexOf('_');
                    Guid scheme; int n;
                    if (cut < 0 || !Guid.TryParse(rest.Substring(0, cut), out scheme) || !int.TryParse(rest.Substring(cut + 1), out n) || n < 0 || n > 5)
                        continue;
                    uint now;
                    if (Read(scheme, n, out now) && now == NoBoost) // otherwise someone else set it since: leave it
                    {
                        if (Write(scheme, n, (uint)Math.Min(kv.Value, 100))) changed = true; else ok = false;
                    }
                    Settings.WriteInt(kv.Key, -1);
                }
                Guid active;
                if (changed && ActiveScheme(out active) && PowerSetActiveScheme(IntPtr.Zero, ref active) != 0) ok = false;
                return ok;
            }
        }
    }
}
