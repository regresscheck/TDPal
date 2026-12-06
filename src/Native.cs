using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TDPal
{
    // Win32 interop: HID enumeration/feature reports, XInput, foreground window.
    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct SP_DEVICE_INTERFACE_DATA
        {
            public int cbSize;
            public Guid InterfaceClassGuid;
            public int Flags;
            public IntPtr Reserved;
        }

        [DllImport("hid.dll")] internal static extern void HidD_GetHidGuid(out Guid g);
        [DllImport("hid.dll", SetLastError = true)] internal static extern bool HidD_SetFeature(SafeFileHandle h, byte[] b, int n);
        [DllImport("hid.dll", SetLastError = true)] internal static extern bool HidD_GetFeature(SafeFileHandle h, byte[] b, int n);

        [DllImport("setupapi.dll", SetLastError = true)]
        internal static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr enumerator, IntPtr parent, int flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        internal static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid g, int index, ref SP_DEVICE_INTERFACE_DATA did);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        internal static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA did, IntPtr buf, int size, out int required, IntPtr devInfo);
        [DllImport("setupapi.dll")] internal static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        internal static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

        internal const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, FILE_SHARE_RW = 3, OPEN_EXISTING = 3;

        // The primary screen and its work area (without the taskbar) in pixels, as they are right now (WinForms'
        // Screen keeps old values for a while after a change). TDPal is per-monitor DPI aware (app.manifest), so
        // these are real pixels and Windows never stretches its windows.
        [StructLayout(LayoutKind.Sequential)] internal struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public int dwFlags; }
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
        internal const int WM_DPICHANGED = 0x02E0, WM_DISPLAYCHANGE = 0x007E, WM_SETTINGCHANGE = 0x001A;

        internal static void PrimaryScreen(out System.Drawing.Rectangle bounds, out System.Drawing.Rectangle work)
        {
            var info = new MONITORINFO();
            info.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
            IntPtr mon = MonitorFromPoint(new POINT(), 1); // MONITOR_DEFAULTTOPRIMARY; the primary screen starts at 0,0
            if (mon != IntPtr.Zero && GetMonitorInfo(mon, ref info))
            {
                bounds = System.Drawing.Rectangle.FromLTRB(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom);
                work = System.Drawing.Rectangle.FromLTRB(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom);
                return;
            }
            bounds = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            work = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
        }

        // How big TDPal draws: from the screen's size in pixels, not from Windows' display scale, so the panel is
        // always the same part of the screen (on the Atlas 8: the full height and 46% of the width) whatever the
        // scale or resolution. 1920x1200 gives 2, as 200% did before.
        internal static float ScreenScale(System.Drawing.Rectangle screen)
        {
            return Math.Max(0.5f, Math.Min(screen.Height / 600f, screen.Width / 960f));
        }

        internal static string[] HidPaths()
        {
            var list = new List<string>();
            Guid g;
            HidD_GetHidGuid(out g);
            IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12); // DIGCF_PRESENT | DIGCF_DEVICEINTERFACE
            try
            {
                for (int i = 0; ; i++)
                {
                    var did = new SP_DEVICE_INTERFACE_DATA();
                    did.cbSize = Marshal.SizeOf(did);
                    if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref did)) break;
                    int req;
                    SetupDiGetDeviceInterfaceDetail(set, ref did, IntPtr.Zero, 0, out req, IntPtr.Zero);
                    IntPtr buf = Marshal.AllocHGlobal(req);
                    try
                    {
                        Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                        if (SetupDiGetDeviceInterfaceDetail(set, ref did, buf, req, out req, IntPtr.Zero))
                            list.Add(Marshal.PtrToStringUni(new IntPtr(buf.ToInt64() + 4)));
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return list.ToArray();
        }

        // Returns the first HID interface path that contains every given lowercase fragment.
        internal static string FindHid(params string[] fragments)
        {
            foreach (string p in HidPaths())
            {
                string lp = p.ToLowerInvariant();
                bool ok = true;
                foreach (string f in fragments) { if (!lp.Contains(f)) { ok = false; break; } }
                if (ok) return p;
            }
            return null;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct XINPUT_GAMEPAD
        {
            public ushort wButtons;
            public byte bLeftTrigger, bRightTrigger;
            public short sThumbLX, sThumbLY, sThumbRX, sThumbRY;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct XINPUT_STATE
        {
            public uint dwPacketNumber;
            public XINPUT_GAMEPAD Gamepad;
        }

        [DllImport("xinput1_4.dll")] internal static extern int XInputGetState(int user, out XINPUT_STATE state);

        // Undocumented (ordinal 108, Windows 8 and later; SDL uses it too): the capabilities plus the controller's USB IDs.
        [StructLayout(LayoutKind.Sequential)]
        internal struct XINPUT_CAPABILITIES_EX
        {
            public byte Type, SubType;
            public ushort Flags;
            public XINPUT_GAMEPAD Gamepad;
            public ushort LeftMotor, RightMotor;
            public ushort VendorId, ProductId, VersionNumber, Unknown1;
            public uint Unknown2;
        }

        [DllImport("xinput1_4.dll", EntryPoint = "#108")] internal static extern int XInputGetCapabilitiesEx(int one, int user, int flags, out XINPUT_CAPABILITIES_EX caps);

        [StructLayout(LayoutKind.Sequential)]
        internal struct XINPUT_VIBRATION { public ushort wLeftMotorSpeed, wRightMotorSpeed; }

        [DllImport("xinput1_4.dll")] internal static extern int XInputSetState(int user, ref XINPUT_VIBRATION vibration);

        [StructLayout(LayoutKind.Sequential)]
        internal struct HIDP_CAPS
        {
            public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
                NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices, NumberFeatureButtonCaps,
                NumberFeatureValueCaps, NumberFeatureDataIndices;
        }

        [DllImport("hid.dll")] internal static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr p);
        [DllImport("hid.dll")] internal static extern bool HidD_FreePreparsedData(IntPtr p);
        [DllImport("hid.dll")] internal static extern int HidP_GetCaps(IntPtr p, out HIDP_CAPS caps);

        // Usage page and output report length of a HID collection (opened with no access rights); false if unknown.
        internal static bool HidCaps(string path, out ushort usagePage, out int outputLength)
        {
            usagePage = 0; outputLength = 0;
            using (SafeFileHandle h = CreateFile(path, 0, FILE_SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return false;
                IntPtr p;
                if (!HidD_GetPreparsedData(h, out p)) return false;
                try
                {
                    HIDP_CAPS c;
                    if (HidP_GetCaps(p, out c) != 0x00110000) return false; // HIDP_STATUS_SUCCESS
                    usagePage = c.UsagePage; outputLength = c.OutputReportByteLength;
                    return true;
                }
                finally { HidD_FreePreparsedData(p); }
            }
        }

        internal const ushort XI_UP = 0x0001, XI_DOWN = 0x0002, XI_LEFT = 0x0004, XI_RIGHT = 0x0008, XI_A = 0x1000, XI_B = 0x2000;
        internal const ushort XI_LB = 0x0100, XI_RB = 0x0200;

        [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

        // Puts a window back above the other topmost windows without activating it. Form.TopMost = true does the same
        // through SetWindowPos without SWP_NOACTIVATE: while TDPal is in the foreground that takes the focus, which
        // closed the tray menu half a second after it opened.
        internal static void KeepOnTop(IntPtr hwnd) { SetWindowPos(hwnd, (IntPtr)(-1), 0, 0, 0, 0, 0x1 | 0x2 | 0x10); } // NOSIZE, NOMOVE, NOACTIVATE
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool BringWindowToTop(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool AttachThreadInput(uint from, uint to, bool attach);
        [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();

        // Makes a window the foreground window. A background process is normally refused, so the second try
        // borrows the input state of the thread that owns the current foreground window.
        internal static bool ForceForeground(IntPtr hwnd)
        {
            if (GetForegroundWindow() == hwnd) return true;
            SetForegroundWindow(hwnd);
            IntPtr fg = GetForegroundWindow();
            if (fg == hwnd) return true;
            uint pid, me = GetCurrentThreadId(), other = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out pid) : 0;
            bool attached = other != 0 && other != me && AttachThreadInput(me, other, true);
            try { BringWindowToTop(hwnd); SetForegroundWindow(hwnd); }
            finally { if (attached) AttachThreadInput(me, other, false); }
            return GetForegroundWindow() == hwnd;
        }

        // ---- low-level hooks, raw input, injected input (PadCapture) ----
        internal delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", SetLastError = true)] internal static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] internal static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] internal static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr GetModuleHandle(string name);

        [StructLayout(LayoutKind.Sequential)]
        internal struct RAWINPUTDEVICE { public ushort UsagePage, Usage; public uint Flags; public IntPtr Target; }

        [DllImport("user32.dll", SetLastError = true)] internal static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);
        [DllImport("user32.dll")] internal static extern uint GetRawInputData(IntPtr rawInput, uint command, IntPtr data, ref uint size, uint headerSize);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern uint GetRawInputDeviceInfo(IntPtr device, uint command, System.Text.StringBuilder data, ref uint size);

        [StructLayout(LayoutKind.Sequential)]
        internal struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct INPUT { public uint type; public MOUSEINPUT mi; } // type 0 = mouse

        [DllImport("user32.dll", SetLastError = true)] internal static extern uint SendInput(uint count, INPUT[] inputs, int size);

        // ---- the panel's back buffer: a 32-bit DIB that GDI+ draws into and GDI copies to the window ----
        [StructLayout(LayoutKind.Sequential)]
        internal struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight;
            public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        }

        [DllImport("gdi32.dll")] internal static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] internal static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] internal static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] internal static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] internal static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] internal static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
        [DllImport("user32.dll")] internal static extern bool GetPointerType(uint pointerId, out int pointerType); // 2 = touch
        internal const int SRCCOPY = 0x00CC0020;

        // ---- screen state ----
        // WM_POWERBROADCAST / PBT_POWERSETTINGCHANGE with this setting reports the screen: 0 off, 1 on, 2 dimmed.
        internal static Guid ConsoleDisplayState = new Guid("6FE69556-704A-47A0-8F24-C28D936FDA47");
        [DllImport("user32.dll", SetLastError = true)] internal static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient, ref Guid setting, int flags);
        [DllImport("ntdll.dll")] static extern int NtPowerInformation(int level, IntPtr inBuf, int inLen, IntPtr outBuf, int outLen);

        // Turns the screen on from Modern Standby for about 25 s ("display burst"); repeat it to keep the screen on.
        // Not a documented call: information level 77 (DisplayBurst) was found by testing on the Atlas 8, where the
        // documented ways (display-required requests, SC_MONITORPOWER, injected input) do nothing in standby.
        // Returns the NTSTATUS; 0 is success.
        internal static int DisplayBurst() { return NtPowerInformation(77, IntPtr.Zero, 0, IntPtr.Zero, 0); }
    }
}
