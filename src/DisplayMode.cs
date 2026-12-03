using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace TDPal
{
    // The primary screen's refresh rate: the same Windows display setting as Settings > Display > Advanced display,
    // changed with ChangeDisplaySettingsEx and saved by Windows. Only rates that Windows lists for the current
    // resolution are offered. Needs no administrator rights.
    internal static class DisplayMode
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public int dmFields;
            public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
            public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string device, int mode, ref DEVMODE dm);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsEx(string device, ref DEVMODE dm, IntPtr hwnd, int flags, IntPtr param);

        const int ENUM_CURRENT_SETTINGS = -1, CDS_UPDATEREGISTRY = 1, CDS_TEST = 2;
        const int DM_BITSPERPEL = 0x40000, DM_PELSWIDTH = 0x80000, DM_PELSHEIGHT = 0x100000, DM_DISPLAYFREQUENCY = 0x400000;

        static DEVMODE New()
        {
            var dm = new DEVMODE();
            dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            return dm;
        }

        // The current rate in Hz, or 0 if it cannot be read.
        public static int Current()
        {
            DEVMODE cur = New();
            return EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref cur) ? cur.dmDisplayFrequency : 0;
        }

        // The rates Windows lists for the current resolution and colour depth, lowest first. A rate one below
        // another (59 next to 60: the same mode in NTSC timing) is left out. Empty if nothing can be read.
        public static int[] Rates()
        {
            var found = new List<int>();
            DEVMODE cur = New();
            if (!EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref cur)) return new int[0];
            for (int i = 0; ; i++)
            {
                DEVMODE m = New();
                if (!EnumDisplaySettings(null, i, ref m)) break;
                if (m.dmPelsWidth != cur.dmPelsWidth || m.dmPelsHeight != cur.dmPelsHeight || m.dmBitsPerPel != cur.dmBitsPerPel) continue;
                if (m.dmDisplayFrequency > 1 && !found.Contains(m.dmDisplayFrequency)) found.Add(m.dmDisplayFrequency);
            }
            found.Sort();
            for (int i = found.Count - 2; i >= 0; i--)
                if (found[i + 1] - found[i] == 1 && found[i] != cur.dmDisplayFrequency) found.RemoveAt(i);
            return found.ToArray();
        }

        // Switches the primary screen to hz at its current resolution. Returns Windows' result code: 0 = done,
        // 1 = needs a restart, negative = refused. With testOnly nothing changes: Windows only says whether it would work.
        public static int Set(int hz, bool testOnly = false)
        {
            DEVMODE cur = New();
            if (!EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref cur)) return -1;
            if (cur.dmDisplayFrequency == hz && !testOnly) return 0;
            cur.dmDisplayFrequency = hz;
            cur.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL | DM_DISPLAYFREQUENCY;
            return ChangeDisplaySettingsEx(null, ref cur, IntPtr.Zero, testOnly ? CDS_TEST : CDS_UPDATEREGISTRY, IntPtr.Zero);
        }
    }
}
