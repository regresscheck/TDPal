using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace TDPal
{
    // Keeps controller presses away from the game while the panel is open.
    //
    // XInput cannot be withheld from other programs, so the built-in controller is switched to its own Desktop
    // mode for as long as the panel is open. In that mode it stays connected but reports nothing through XInput;
    // instead it acts as a keyboard and a mouse: d-pad = arrow keys, A = left click, B = right click, left stick =
    // pointer. Every other button sends nothing (so LB / RB cannot switch tabs: the tab strip is a focus stop).
    // The game keeps the foreground (taking it away minimizes exclusive-fullscreen games), so the keys and clicks
    // are swallowed by low-level hooks before they turn into window messages. A game that reads keyboard or mouse
    // through raw input still sees them: hooks cannot stop raw input.
    //
    // What the controller sends is turned back into button bits for the panel:
    //   arrow keys     low-level keyboard hook, swallowed
    //   clicks         low-level mouse hook swallows every physical left / right click; raw input, which names
    //                  the source device, then decides: from the controller = A / B, from a real mouse = replayed
    // Touch and injected input pass through untouched.
    internal sealed class PadCapture : IDisposable
    {
        const string Marker = "pad_desktop_by_tdpal"; // set while the controller is in Desktop mode because of TDPal
        const int ModeXInput = 1, ModeDesktop = 4;

        readonly AppCore core;
        readonly Form owner;
        readonly object modeGate = new object();
        readonly Native.HookProc keyProc, mouseProc; // fields: the hooks must not outlive their delegates
        readonly Dictionary<IntPtr, bool> isPad = new Dictionary<IntPtr, bool>();
        readonly System.Windows.Forms.Timer releaseTimer = new System.Windows.Forms.Timer();
        IntPtr keyHook, mouseHook;
        bool rawOn;
        volatile bool wanted;    // the controller should be in Desktop mode
        volatile bool switched;  // ... and it is
        int savedMkeys;
        ushort held, latch;      // Native.XI_* bits: held now / pressed since the last Poll
        DateTime releaseBy;
        bool sawHookArrow;

        public PadCapture(AppCore core, Form owner)
        {
            this.core = core;
            this.owner = owner;
            keyProc = KeyHook;
            mouseProc = MouseHook;
            releaseTimer.Interval = 20;
            releaseTimer.Tick += delegate { if (held == 0 || DateTime.UtcNow > releaseBy) Finish(); };
            // A crash or a kill while the panel was open leaves the controller in Desktop mode.
            if (Settings.ReadBool(Marker, false)) ThreadPool.QueueUserWorkItem(delegate { lock (modeGate) core.PadRecoverMode(); });
        }

        // Hooks are in place: the panel reads Poll().
        public bool Running { get { return keyHook != IntPtr.Zero; } }

        // The controller is in Desktop mode: XInput is frozen and must be ignored.
        public bool Active { get { return switched; } }

        // Buttons held, plus any pressed and released again since the last call.
        public ushort Poll()
        {
            ushort b = (ushort)(held | latch);
            latch = 0;
            return b;
        }

        // UI thread. Starts capturing; the mode switch itself happens on a worker a few milliseconds later.
        public void Start()
        {
            releaseTimer.Stop();
            if (!Running && !Install()) return;
            wanted = true;
            ThreadPool.QueueUserWorkItem(delegate { Apply(); });
        }

        // UI thread. Gives the controller back once its buttons are released (at most a second later), so the
        // press that closed the panel does not reach the game either.
        public void Stop()
        {
            if (!Running || releaseTimer.Enabled) return;
            releaseBy = DateTime.UtcNow.AddSeconds(1);
            releaseTimer.Start();
        }

        void Finish()
        {
            releaseTimer.Stop();
            Uninstall();
            wanted = false;
            ThreadPool.QueueUserWorkItem(delegate { Apply(); });
        }

        // UI thread, on exit: puts the controller back before returning.
        public void Dispose()
        {
            releaseTimer.Stop();
            releaseTimer.Dispose();
            Uninstall();
            wanted = false;
            Apply();
        }

        bool Install()
        {
            var rid = new[] { new Native.RAWINPUTDEVICE { UsagePage = 1, Usage = 2, Flags = 0x100 /* RIDEV_INPUTSINK */, Target = owner.Handle } };
            if (!Native.RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf(typeof(Native.RAWINPUTDEVICE))))
            {
                AppLog.Write("controller capture off: raw input registration failed (" + Marshal.GetLastWin32Error() + ")");
                return false;
            }
            rawOn = true;
            IntPtr mod = Native.GetModuleHandle(null);
            keyHook = Native.SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, keyProc, mod, 0);
            mouseHook = Native.SetWindowsHookEx(14 /* WH_MOUSE_LL */, mouseProc, mod, 0);
            if (keyHook == IntPtr.Zero || mouseHook == IntPtr.Zero)
            {
                AppLog.Write("controller capture off: hook failed (" + Marshal.GetLastWin32Error() + ")");
                Uninstall();
                return false;
            }
            held = latch = 0;
            return true;
        }

        void Uninstall()
        {
            if (keyHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(keyHook); keyHook = IntPtr.Zero; }
            if (mouseHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(mouseHook); mouseHook = IntPtr.Zero; }
            if (rawOn)
            {
                var rid = new[] { new Native.RAWINPUTDEVICE { UsagePage = 1, Usage = 2, Flags = 1 /* RIDEV_REMOVE */, Target = IntPtr.Zero } };
                Native.RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf(typeof(Native.RAWINPUTDEVICE)));
                rawOn = false;
            }
            held = latch = 0;
        }

        // Brings the controller's mode in line with "wanted". Any thread; one at a time.
        void Apply()
        {
            lock (modeGate)
            {
                try
                {
                    bool want = wanted;
                    if (want == switched) return;
                    if (want)
                    {
                        int mode, mkeys;
                        if (!core.PadReadMode(out mode, out mkeys)) { GiveUp("the controller did not answer"); return; }
                        if (mode != ModeXInput) { GiveUp("the controller is in mode " + mode + ", not XInput"); return; }
                        savedMkeys = mkeys;
                        Settings.WriteBool(Marker, true);
                        if (!core.PadSetMode(ModeDesktop, mkeys))
                        {
                            Settings.WriteBool(Marker, false);
                            GiveUp("the controller did not switch mode");
                            return;
                        }
                        switched = true;
                        // XInput keeps its last report while the controller is in Desktop mode; note anything left held.
                        Thread.Sleep(60);
                        string stuck = "";
                        for (int u = 0; u < 4; u++)
                        {
                            Native.XINPUT_STATE st;
                            if (Native.XInputGetState(u, out st) == 0 && (st.Gamepad.wButtons != 0 || st.Gamepad.bLeftTrigger > 30 || st.Gamepad.bRightTrigger > 30))
                                stuck = "; XInput still shows buttons 0x" + st.Gamepad.wButtons.ToString("X4") + " triggers " + st.Gamepad.bLeftTrigger + "/" + st.Gamepad.bRightTrigger;
                        }
                        AppLog.Write("panel open: controller to Desktop mode" + stuck);
                    }
                    else
                    {
                        if (!core.PadSetMode(ModeXInput, savedMkeys))
                        {
                            AppLog.Write("panel closed: the controller did not switch back to XInput (retried on the next close or on exit)");
                            return;
                        }
                        switched = false;
                        Settings.WriteBool(Marker, false);
                        AppLog.Write("panel closed: controller back to XInput mode");
                    }
                }
                catch (Exception ex) { AppLog.Write("controller capture error: " + ex.Message); }
            }
        }

        // Capture is not possible this time: take the hooks out so the panel reads XInput as before.
        void GiveUp(string why)
        {
            AppLog.Write("controller capture off: " + why);
            wanted = false;
            try { owner.BeginInvoke((MethodInvoker)delegate { if (!wanted && !switched) { releaseTimer.Stop(); Uninstall(); } }); }
            catch { }
        }

        // After a crash: if the marker says TDPal left the controller in Desktop mode, put it back. Caller serializes.
        public static void Recover(PadVibration pad)
        {
            try
            {
                if (!Settings.ReadBool(Marker, false)) return;
                int mode, mkeys;
                if (!pad.ReadMode(out mode, out mkeys)) return; // keep the marker: try again next time
                if (mode == ModeDesktop)
                {
                    bool ok = pad.SetMode(ModeXInput, mkeys);
                    AppLog.Write("controller was left in Desktop mode: " + (ok ? "switched back to XInput" : "switch back failed"));
                    if (!ok) return;
                }
                Settings.WriteBool(Marker, false);
            }
            catch (Exception ex) { AppLog.Write("controller mode recovery failed: " + ex.Message); }
        }

        void Set(ushort bit, bool down)
        {
            if (down) { held |= bit; latch |= bit; }
            else held = (ushort)(held & ~bit);
        }

        IntPtr KeyHook(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                int vk = Marshal.ReadInt32(l), flags = Marshal.ReadInt32(l, 8);
                ushort bit = vk == 0x26 ? Native.XI_UP : vk == 0x28 ? Native.XI_DOWN : vk == 0x25 ? Native.XI_LEFT : vk == 0x27 ? Native.XI_RIGHT : (ushort)0;
                if (bit != 0 && (flags & 0x10) == 0) // an arrow key that is not injected
                {
                    if (!sawHookArrow) { sawHookArrow = true; AppLog.Write("controller capture: arrow keys arrive through the hook"); }
                    Set(bit, (flags & 0x80) == 0);
                    return (IntPtr)1;
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
        }

        IntPtr MouseHook(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                int msg = (int)w, flags = Marshal.ReadInt32(l, 12);
                long extra = (long)Marshal.ReadIntPtr(l, IntPtr.Size == 8 ? 24 : 20);
                bool physical = (flags & 3) == 0 && (extra & 0xFFFFFF00L) != 0xFF515700L; // not injected, not touch or pen
                // left / right button down or up: swallowed here, decided in OnRawInput
                if (physical && (msg == 0x201 || msg == 0x202 || msg == 0x204 || msg == 0x205)) return (IntPtr)1;
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
        }

        // WM_INPUT from the owner window (mouse only): clicks from the controller are A / B, clicks from any other
        // mouse were swallowed by the hook and are replayed here.
        public void OnRawInput(IntPtr rawInput)
        {
            if (!Running) return;
            uint hs = (uint)(8 + 2 * IntPtr.Size), size = 0;
            Native.GetRawInputData(rawInput, 0x10000003, IntPtr.Zero, ref size, hs);
            if (size < hs + 12 || size > 4096) return;
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (Native.GetRawInputData(rawInput, 0x10000003, buf, ref size, hs) != size) return;
                if (Marshal.ReadInt32(buf) != 0) return; // RIM_TYPEMOUSE
                IntPtr dev = Marshal.ReadIntPtr(buf, 8);
                if (dev == IntPtr.Zero) return;           // touch and injected input carry no device
                int bf = (ushort)Marshal.ReadInt16(buf, (int)hs + 4) & 0xF; // left down, left up, right down, right up
                if (bf == 0) return;
                if (IsPad(dev))
                {
                    if ((bf & 1) != 0) Set(Native.XI_A, true);
                    if ((bf & 2) != 0) Set(Native.XI_A, false);
                    if ((bf & 4) != 0) Set(Native.XI_B, true);
                    if ((bf & 8) != 0) Set(Native.XI_B, false);
                }
                else
                {
                    if ((bf & 1) != 0) Click(0x0002);
                    if ((bf & 2) != 0) Click(0x0004);
                    if ((bf & 4) != 0) Click(0x0008);
                    if ((bf & 8) != 0) Click(0x0010);
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        static void Click(uint flag)
        {
            var input = new Native.INPUT[1];
            input[0].type = 0;
            input[0].mi.dwFlags = flag;
            Native.SendInput(1, input, Marshal.SizeOf(typeof(Native.INPUT)));
        }

        bool IsPad(IntPtr dev)
        {
            bool pad;
            if (isPad.TryGetValue(dev, out pad)) return pad;
            uint size = 512;
            var sb = new StringBuilder(512);
            uint n = Native.GetRawInputDeviceInfo(dev, 0x20000007 /* RIDI_DEVICENAME */, sb, ref size);
            pad = n > 0 && n != uint.MaxValue && sb.ToString().IndexOf("VID_0502&PID_F901", StringComparison.OrdinalIgnoreCase) >= 0;
            isPad[dev] = pad;
            return pad;
        }
    }
}
